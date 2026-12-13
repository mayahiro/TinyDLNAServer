using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TinyDLNAServer;

internal static class TrayFiles
{
    internal static nint OpenConfiguration(string file, string systemDirectory, Func<string, string?, nint> open)
    {
        const int NoAssociation = 31; // SE_ERR_NOASSOC
        nint result = open(file, null);
        if (result != NoAssociation || !Path.IsPathFullyQualified(systemDirectory)) return result;
        // Never search the working directory or PATH for an editor.
        return open(Path.Combine(systemDirectory, "notepad.exe"), $"\"{file}\"");
    }
}

[SupportedOSPlatform("windows")]
internal sealed unsafe partial class Tray(ServerLog log)
{
    private const string Name = "TinyDLNAServer";
    private const uint IconMessage = 0x8001, UpdateMessage = 0x8002;
    private static Tray? _active;
    private readonly ConcurrentQueue<ServerUpdate> _updates = new();
    private nint _window;
    private nint _icon;
    private uint _taskbarCreated;
    private string _status = "起動中";
    private string? _startupError;
    private DlnaServerRuntime _runtime = null!;
    private int _closing;

    internal static void Error(string text) => MessageBoxW(0, text, Name, 0x10);

    internal void Update(ServerUpdate update)
    {
        if (Volatile.Read(ref _closing) != 0) return;
        _updates.Enqueue(update);
        var window = Volatile.Read(ref _window);
        if (window != 0) PostMessageW(window, UpdateMessage, 0, 0);
    }

    internal void Run(DlnaServerRuntime runtime, bool created)
    {
        // Keep the network subscription on the main MTA. Shell extensions share the UI message pump.
        ExceptionDispatchInfo? failure = null;
        var ui = new Thread(() =>
        {
            try { RunMessageLoop(runtime, created); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        failure?.Throw();
    }

    private void RunMessageLoop(DlnaServerRuntime runtime, bool created)
    {
        _active = this;
        _runtime = runtime;
        var module = GetModuleHandleW(0);
        _icon = LoadImageW(module, 32512, 1, 16, 16, 0x8000);
        if (_icon == 0) _icon = LoadImageW(0, 32512, 1, 16, 16, 0x8000);
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        fixed (char* name = Name)
        {
            var cls = new WindowClass
            {
                Size = (uint)sizeof(WindowClass),
                Procedure = &WindowProc,
                Instance = module,
                ClassName = name
            };
            if (RegisterClassExW(&cls) == 0) throw new InvalidOperationException("ウィンドウ登録失敗");
            _window = CreateWindowExW(0, name, name, 0, 0, 0, 0, 0, 0, 0, module, 0);
        }
        if (_window == 0) throw new InvalidOperationException("トレイ初期化失敗");
        try
        {
            Notify(0);
            log.Write("トレイ表示完了");
            if (created) Notify(1, Program.FirstRun);
            _ = Task.Run(runtime.StartAsync);
            Message message;
            while (_closing == 0 && GetMessageW(&message, 0, 0, 0) > 0)
            {
                TranslateMessage(&message);
                DispatchMessageW(&message);
                if (_closing == 0 && _startupError is { } error)
                {
                    _startupError = null;
                    MessageBoxW(_window, error, Name, 0x10);
                }
            }
        }
        finally
        {
            Shutdown();
            DestroyWindow(_window);
            Volatile.Write(ref _window, 0);
            _active = null;
        }
    }

    private void Shutdown()
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0) return;
        try { _runtime.StopAsync().GetAwaiter().GetResult(); }
        finally { Notify(2); PostQuitMessage(0); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WindowProc(nint window, uint message, nuint w, nint l)
    {
        try
        {
            if (_active is { } tray) return tray.Process(window, message, w, l);
        }
        catch (Exception ex) { _active?.LogError(ex); }
        return DefWindowProcW(window, message, w, l);
    }

    private void LogError(Exception ex) => log.Write($"トレイ処理エラー {ex.Message}", Level.Error);

    private nint Process(nint window, uint message, nuint w, nint l)
    {
        if (message == SessionEnd.Query) return 1;
        if (SessionEnd.Confirmed(message, w) || message == 0x10) { Shutdown(); return 0; }
        if (message == SessionEnd.End) return 0;
        if (_closing != 0) return DefWindowProcW(window, message, w, l);
        if (message == _taskbarCreated && _taskbarCreated != 0) { Notify(0); return 0; }
        if (message == IconMessage && l is 0x205 or 0x7b) { Menu(); return 0; }
        if (message == UpdateMessage)
        {
            while (_closing == 0 && _updates.TryDequeue(out var update))
            {
                _status = update.Text;
                if (update.StartupError) _startupError = update.Notice;
                Notify(1, update.StartupError ? null : update.Notice);
            }
            return 0;
        }
        return DefWindowProcW(window, message, w, l);
    }

    private void Notify(uint command, string? notice = null)
    {
        if (_closing != 0 && command != 2) return;
        const uint messageIconTip = 7, info = 0x10;
        var data = new IconData
        {
            Size = (uint)sizeof(IconData),
            Window = _window,
            Id = 1,
            Callback = IconMessage,
            Icon = _icon,
            Flags = messageIconTip,
            InfoFlags = 1
        };
        string tip = $"{Name} - {_status}";
        tip.AsSpan(0, Math.Min(127, tip.Length)).CopyTo(new Span<char>(data.Tip, 128));
        if (notice != null)
        {
            data.Flags |= info;
            notice.AsSpan(0, Math.Min(255, notice.Length)).CopyTo(new Span<char>(data.Info, 256));
            Name.AsSpan().CopyTo(new Span<char>(data.Title, 64));
        }
        if (Shell_NotifyIconW(command, &data) == 0) log.Write("トレイアイコン操作失敗", Level.Warning);
    }

    private void Open(bool configuration)
    {
        nint Execute(string file, string? args) => ShellExecuteW(_window, "open", file, args, 0, 1);
        var target = configuration ? "設定ファイル" : "ログフォルダ";
        try
        {
            if (!configuration) Directory.CreateDirectory(log.Folder);
            nint result = configuration
                ? TrayFiles.OpenConfiguration(Settings.FileName, Environment.SystemDirectory, Execute)
                : Execute(log.Folder, null);
            if (result > 32) return;
            log.Write($"{target}を開けません ShellExecuteW {result}", Level.Error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Write($"{target}を開けません {ex.Message}", Level.Error);
        }
        Notify(1, $"{target}を開けません。アクセス権や関連付けを確認してください");
    }

    private void Menu()
    {
        var menu = CreatePopupMenu();
        if (menu == 0) return;
        try
        {
            AppendMenuW(menu, 3, 0, _status);
            AppendMenuW(menu, 0x800, 0, null);
            AppendMenuW(menu, 0, 1, "メディアを再スキャン");
            AppendMenuW(menu, 0, 2, "設定を再読み込み");
            AppendMenuW(menu, 0, 3, "設定ファイルを開く");
            AppendMenuW(menu, 0, 4, "ログフォルダを開く");
            AppendMenuW(menu, 0x800, 0, null);
            AppendMenuW(menu, 0, 5, "終了");
            GetCursorPos(out var position);
            SetForegroundWindow(_window);
            var command = TrackPopupMenuEx(menu, 0x102, position.X, position.Y, _window, 0);
            if (_closing != 0) return;
            PostMessageW(_window, 0, 0, 0);
            switch (command)
            {
                case 1: _runtime.Rescan(); break;
                case 2: _ = Task.Run(_runtime.ReloadConfigAsync); break;
                case 3: Open(configuration: true); break;
                case 4: Open(configuration: false); break;
                case 5: Shutdown(); break;
            }
        }
        finally { DestroyMenu(menu); }
    }
}

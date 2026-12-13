using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TinyDLNAServer;

[SupportedOSPlatform("windows")]
internal sealed unsafe partial class Tray(ServerLog log)
{
    private const string Name = "TinyDLNAServer";
    private const uint IconMessage = 0x8001, UpdateMessage = 0x8002;
    private static Tray? _active;
    private readonly ConcurrentQueue<(string Text, string? Notice)> _updates = new();
    private nint _window;
    private nint _icon;
    private uint _taskbarCreated;
    private string _status = "起動中";
    private DlnaServerRuntime _runtime = null!;
    private int _closing;

    internal static void Error(string text) => MessageBoxW(0, text, Name, 0x10);

    internal void Update(string text, string? notice)
    {
        _updates.Enqueue((text, notice));
        var window = Volatile.Read(ref _window);
        if (window != 0) PostMessageW(window, UpdateMessage, 0, 0);
    }

    internal void Run(DlnaServerRuntime runtime, bool created)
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
            while (GetMessageW(&message, 0, 0, 0) > 0)
            {
                TranslateMessage(&message);
                DispatchMessageW(&message);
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
        if (message == _taskbarCreated && _taskbarCreated != 0) { Notify(0); return 0; }
        if (message == IconMessage && l is 0x205 or 0x7b) { Menu(); return 0; }
        if (message == UpdateMessage)
        {
            while (_updates.TryDequeue(out var update))
            {
                _status = update.Text;
                Notify(1, update.Notice);
                if (update.Notice != null && _runtime.State == ServerState.Error) Error(update.Notice);
            }
            return 0;
        }
        return DefWindowProcW(window, message, w, l);
    }

    private void Notify(uint command, string? notice = null)
    {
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
            PostMessageW(_window, 0, 0, 0);
            switch (command)
            {
                case 1: _runtime.Rescan(); break;
                case 2: _ = Task.Run(_runtime.ReloadConfigAsync); break;
                case 3:
                case 4:
                    if (ShellExecuteW(_window, "open", command == 3 ? Settings.FileName : log.Folder, 0, 0, 1) <= 32)
                        Error("開けません。ファイルの関連付けを確認してください");
                    break;
                case 5: Shutdown(); break;
            }
        }
        finally { DestroyMenu(menu); }
    }
}

using System.Net.NetworkInformation;

namespace TinyDLNAServer;

internal static class SessionEnd
{
    internal const uint Query = 0x11, End = 0x16;
    internal static bool Confirmed(uint message, nuint wParam) => message == End && wParam != 0;
}

internal static class Program
{
    internal const string FirstRun = "config.jsonc を作成しました。共有フォルダを設定して再読み込みしてください";

    [MTAThread]
    private static int Main(string[] args)
    {
        bool console = !OperatingSystem.IsWindows() || args.Contains("--console");
        if (OperatingSystem.IsWindows() && console) Tray.AllocConsole();
        var log = new ServerLog(Path.Combine(AppContext.BaseDirectory, "logs"), console);
        try
        {
            using var instance = OperatingSystem.IsWindows() ? LockInstance(log) : null;
            if (OperatingSystem.IsWindows() && instance == null)
            {
                Tray.Error("このフォルダから既に起動しています");
                return 1;
            }
            log.Write("起動開始");
            bool created = Settings.CreateTemplate(Settings.FileName);
            var dev = new DevelopmentPlatform();
            using INetworkChangeMonitor? windows = OperatingSystem.IsWindows() ? new NetworkList(log) : null;
            var selection = new NetworkSelection(windows as INetworkProfileProvider ?? dev, log);
            IFileBoundaryVerifier boundary = OperatingSystem.IsWindows() ? new WindowsBoundary() : dev;
            var tray = OperatingSystem.IsWindows() && !console ? new Tray(log) : null;
            bool monitoring = false;
            var runtime = new DlnaServerRuntime(boundary, n => monitoring ? selection.Select(n) : [], log, (text, notice) =>
            {
                if (OperatingSystem.IsWindows() && tray != null) tray.Update(text, notice);
                else Console.WriteLine(notice ?? text);
            });
            windows?.Subscribe(runtime.NetworkChanged);
            void Changed(object? sender, EventArgs e) => runtime.NetworkChanged();
            try
            {
                NetworkChange.NetworkAddressChanged += Changed;
                monitoring = true;
            }
            catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
            {
                log.Write($"ネットワーク変更を監視できないため公開を停止します {ex.Message}", Level.Error);
            }
            try
            {
                if (OperatingSystem.IsWindows() && tray != null) tray.Run(runtime, created);
                else RunConsole(runtime, created);
            }
            finally
            {
                if (monitoring) NetworkChange.NetworkAddressChanged -= Changed;
                runtime.StopAsync().GetAwaiter().GetResult();
            }
            log.Write("終了");
            return 0;
        }
        catch (Exception ex)
        {
            log.Write($"起動エラー {ex.Message}", Level.Error);
            if (OperatingSystem.IsWindows() && !console) Tray.Error("起動できません。書き込み権限とログを確認してください");
            return 1;
        }
    }

    private static void RunConsole(DlnaServerRuntime runtime, bool created)
    {
        using var quit = new ManualResetEventSlim();
        void Cancel(object? sender, ConsoleCancelEventArgs e) { e.Cancel = true; quit.Set(); }
        Console.CancelKeyPress += Cancel;
        try
        {
            if (created) Console.WriteLine(FirstRun);
            runtime.StartAsync().GetAwaiter().GetResult();
            quit.Wait();
        }
        finally { Console.CancelKeyPress -= Cancel; }
    }

    private static Mutex? LockInstance(ServerLog log)
    {
        var name = "TinyDLNAServer_" + Settings.HashPath(Path.GetFullPath(AppContext.BaseDirectory));
        try
        {
            try { return Create(@"Global\" + name); }
            catch (IOException)
            {
                log.Write("グローバル排他を作成できないためセッション内で排他します", Level.Warning);
                return Create(@"Local\" + name);
            }
        }
        catch (UnauthorizedAccessException) { return null; }

        static Mutex? Create(string name)
        {
            var mutex = new Mutex(false, name, out bool created);
            if (created) return mutex;
            mutex.Dispose();
            return null;
        }
    }
}

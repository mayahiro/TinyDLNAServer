using System.Diagnostics;
using System.Text;

namespace TinyDLNAServer;

internal enum Level { Debug, Information, Warning, Error }

internal sealed class ServerLog(string folder, bool console = false)
{
    private readonly Lock _lock = new();
    private LogSettings _settings = new();
    private volatile Level _level = Level.Information;
    internal string Folder => folder;
    internal bool DebugEnabled => _level == Level.Debug;

    internal void Sample(string phase)
    {
        if (!DebugEnabled || !OperatingSystem.IsWindows()) return;
        try
        {
            using var process = Process.GetCurrentProcess();
            Write($"{phase} workingSet={process.WorkingSet64} peakWorkingSet={process.PeakWorkingSet64} " +
                $"gcAllocated={GC.GetTotalAllocatedBytes()} handles={process.HandleCount} " +
                $"cpuMs={process.TotalProcessorTime.TotalMilliseconds:F0}", Level.Debug);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Write($"計測できません {ex.Message}", Level.Debug);
        }
    }

    internal void Configure(LogSettings settings)
    {
        lock (_lock)
        {
            _settings = settings;
            _level = Enum.Parse<Level>(settings.Level);
        }
    }

    internal void Write(string message, Level level = Level.Information)
    {
        if (level < _level) return;
        lock (_lock)
        {
            try
            {
                var line = $"{DateTimeOffset.Now:O} [{level}] {message.ReplaceLineEndings(" ")}{Environment.NewLine}";
                if (console) Console.Error.Write(line);
                Directory.CreateDirectory(folder);
                var file = new FileInfo(Name(0));
                if (file.Exists && file.Length + Encoding.UTF8.GetByteCount(line) > _settings.MaxFileSizeMb * 1048576L)
                {
                    File.Delete(Name(_settings.MaxRetainedFiles - 1));
                    for (int i = _settings.MaxRetainedFiles - 2; i >= 0; i--)
                        if (File.Exists(Name(i))) File.Move(Name(i), Name(i + 1), true);
                }
                File.AppendAllText(file.FullName, line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Disk failures must not stop a transfer or recursively invoke the logger.
            }
        }
    }

    private string Name(int i) => Path.Combine(folder, i == 0 ? "tinydlnaserver.log" : $"tinydlnaserver.{i}.log");
}

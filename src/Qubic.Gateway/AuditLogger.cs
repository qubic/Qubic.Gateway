using Serilog;
using Serilog.Core;

namespace Qubic.Gateway;

/// <summary>
/// Builds the gateway's Serilog logger: console always, plus a rolling daily audit
/// file when <c>QG_LOG_FILE</c> is set. Extracted from Program.cs so the file-sink
/// configuration — the part that silently failed in production — is testable.
///
/// Two defects are fixed here:
///   1. <b>shared:true is NOT used.</b> Combined with rollOnFileSizeLimit it makes the
///      sink report the target as "locked" and write NOTHING under the chiseled,
///      read-only container (reproduced: empty /data/logs on a live node). A single
///      gateway process never needs cross-process shared writing.
///   2. <b>SelfLog is enabled.</b> The file sink reports failures (a locked file, an
///      unwritable path) to Serilog's SelfLog ONLY. Without wiring it, a broken sink
///      fails SILENTLY — leaving the operator an empty log dir and a false sense of
///      durable audit retention. We surface it so it can never hide again.
/// </summary>
public static class AuditLogger
{
    public const string Template =
        "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} {Level:u3}] {Message:lj}{NewLine}{Exception}";

    public const long FileSizeLimitBytes = 50L * 1024 * 1024;
    /// <summary>Audit retention window. Time-based so "kept N days" holds even when a busy day
    /// rolls several size-limited files (a plain file COUNT would then evict far sooner than N days).</summary>
    public const int RetainedDays = 31;
    /// <summary>Safety ceiling on the number of retained files, so a pathological roll-storm can't
    /// grow the log dir without bound; in normal operation the time window governs.</summary>
    public const int RetainedFileCount = 100;

    /// <param name="logFile">Rolling-file path, or null/empty for console only.</param>
    /// <param name="selfLog">Where Serilog's internal sink errors go (default: stderr).</param>
    public static Logger Create(string? logFile, Action<string>? selfLog = null)
    {
        // Make sink failures LOUD instead of silent (defect 2).
        Serilog.Debugging.SelfLog.Enable(selfLog ?? (m => Console.Error.WriteLine("[serilog] " + m)));

        var cfg = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .Enrich.FromLogContext()
            .Enrich.WithProperty("service", "qubic-gateway")
            .WriteTo.Console(outputTemplate: Template);

        if (!string.IsNullOrWhiteSpace(logFile))
        {
            // Pre-create the directory so a missing folder can't quietly defeat the sink.
            var dir = Path.GetDirectoryName(logFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            cfg = cfg.WriteTo.File(
                logFile,
                outputTemplate: Template,
                rollingInterval: RollingInterval.Day,
                rollOnFileSizeLimit: true,
                fileSizeLimitBytes: FileSizeLimitBytes,
                retainedFileCountLimit: RetainedFileCount,
                retainedFileTimeLimit: TimeSpan.FromDays(RetainedDays));
                // NB: deliberately NO shared:true — see class remarks (defect 1).
        }
        return cfg.CreateLogger();
    }
}

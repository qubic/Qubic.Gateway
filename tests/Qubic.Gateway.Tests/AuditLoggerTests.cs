using Qubic.Gateway;
using Serilog;
using Xunit;

namespace Qubic.Gateway.Tests;

/// <summary>
/// Guards the audit-file sink fix. In production the configured rolling file wrote
/// NOTHING (empty /data/logs on a live node): shared:true + rollOnFileSizeLimit made
/// the sink report the target "locked" under the chiseled read-only container, and the
/// failure was swallowed because SelfLog was never wired. The exact shared-mode failure
/// is environment-specific (reproduced in a chiseled read-only container, not here); these
/// tests lock in the surrounding guarantees: the sink actually writes, a missing directory
/// is created, and sink errors are surfaced instead of hidden.
/// </summary>
public class AuditLoggerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "qg-audit-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Serilog.Debugging.SelfLog.Disable();
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void File_logging_actually_writes_a_rolling_file_with_the_message()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "gateway-.log");

        using (var log = AuditLogger.Create(path))
            log.Information("audit probe {N}", 42);   // disposed → flushed

        var files = Directory.GetFiles(_dir, "gateway-*.log");
        Assert.Single(files);
        Assert.Contains("audit probe 42", File.ReadAllText(files[0]));
    }

    [Fact]
    public void A_missing_log_directory_is_created_so_a_bad_path_cannot_silently_defeat_the_sink()
    {
        var nested = Path.Combine(_dir, "logs", "deep");   // does NOT exist yet
        var path = Path.Combine(nested, "gateway-.log");

        using (var log = AuditLogger.Create(path))
            log.Information("in a freshly created directory");

        Assert.True(Directory.Exists(nested));
        Assert.Single(Directory.GetFiles(nested, "gateway-*.log"));
    }

    [Fact]
    public void Console_only_mode_writes_no_file_and_does_not_throw()
    {
        Directory.CreateDirectory(_dir);
        using (var log = AuditLogger.Create(null))
            log.Information("console only");

        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Sink_errors_are_surfaced_through_SelfLog_not_swallowed()
    {
        var captured = new List<string>();
        // Create wires SelfLog to our callback — the fix that turns a silent sink failure
        // into a visible one. Pre-fix, SelfLog was never enabled, so nothing was captured.
        using var log = AuditLogger.Create(Path.Combine(_dir, "gateway-.log"), selfLog: m => { lock (captured) captured.Add(m); });

        Serilog.Debugging.SelfLog.WriteLine("simulated sink failure {0}", "x");

        Assert.Contains(captured, m => m.Contains("simulated sink failure"));
    }
}

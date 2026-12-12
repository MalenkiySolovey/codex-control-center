using System.Text.Json;
using Codex.RuntimeKit.Desktop.Discovery;

namespace CodexSwitcher.Infra.Codex.Runtime;

/// <summary>The last verified explicit Stop, recorded under an exclusive CCC profile lease.</summary>
internal sealed record CodexStoppedWorkspaceReceipt(Guid SessionId, string Home, string StoreBuild)
{
    private const string QualifiedStoreBuild = "26.1209.2770.0";
    private const int MaximumBytes = 32 * 1024;

    internal static bool IsQualified(CodexDesktopInstallation installation) =>
        installation.PackageFamilyName == "OpenAI.Codex_2p2nqsd0c76g0" &&
        installation.Version?.ToString() == QualifiedStoreBuild;

    internal static void Invalidate(FileStream lease)
    {
        lease.SetLength(0);
        lease.Position = 0;
        lease.Flush(flushToDisk: true);
    }

    internal static void Record(FileStream lease, Guid sessionId, string home)
    {
        var receipt = JsonSerializer.SerializeToUtf8Bytes(new CodexStoppedWorkspaceReceipt(sessionId, home, QualifiedStoreBuild));
        Invalidate(lease);
        lease.Write(receipt);
        lease.Flush(flushToDisk: true);
    }

    internal static bool Matches(FileStream lease, string home)
    {
        if (lease.Length is 0 or > MaximumBytes) return false;
        lease.Position = 0;
        try
        {
            return JsonSerializer.Deserialize<CodexStoppedWorkspaceReceipt>(lease) is
                { StoreBuild: QualifiedStoreBuild } receipt && receipt.SessionId != Guid.Empty &&
                string.Equals(receipt.Home, home, StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException) { return false; }
    }
}

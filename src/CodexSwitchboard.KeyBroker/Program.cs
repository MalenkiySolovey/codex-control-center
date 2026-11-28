using System.Globalization;
using System.Text;
using CodexSwitcher.Infra.Common.Paths;
using CodexSwitcher.Infra.Common.Storage;
using CodexSwitcher.Infra.Providers.Secrets;
using Credential.VaultKit;
using Credential.VaultKit.Broker;

namespace CodexSwitchboard.KeyBroker;

/// <summary>One-shot Codex auth.command adapter. Success writes one token line to the inherited pipe.</summary>
public static class Program
{
    public static int Main(string[] args)
    {
        var keyOption = ReadOption(args, "--key-id", out _);
        if (!Guid.TryParse(keyOption, out var keyId))
            return Fail(1, "Invalid arguments. Expected: --key-id <GUID>");
        var expectedRevision = ReadOption(args, "--revision", out var revisionSpecified);
        if (revisionSpecified && !IsRevision(expectedRevision))
            return Fail(1, "Invalid credential revision.");

        try
        {
            if (!WindowsInheritedPipePeer.TryAuthenticateStdout(out var peer))
                return Fail(7, "Key broker caller could not be verified.");

            var paths = expectedRevision is null ? new AppPaths() : GetInstalledPaths();
            var store = new ApiKeySecretStore(
                new DpapiSecretProtector(), new PhysicalFileSystem(), paths.ApiKeysDir, legacyKeysDir: paths.LegacyApiKeysDir);
            var reference = new SecretReference(keyId);
            var initial = store.ReadForBroker(reference);
            if (initial is null)
                return Fail(3, "API key credential not found.");
            if (expectedRevision is not null && !string.Equals(initial.Revision, expectedRevision, StringComparison.Ordinal))
                return Fail(7, "The credential changed. Start a new managed session.");

            var broker = new SecretBroker(id =>
            {
                var snapshot = store.ReadForBroker(id);
                if (snapshot is null)
                    return null;
                var token = snapshot.Value.Trim();
                if (token.Any(char.IsControl))
                    throw new SecretTextException(SecretTextError.InvalidFormat);
                return new BrokerSecret(Encoding.UTF8.GetBytes(token), snapshot.ContentRevision);
            });
            var grant = broker.Authorize(peer, reference, initial.ContentRevision);
            if (!WindowsInheritedPipePeer.TryAuthenticateStdout(out var verifiedPeer))
                return Fail(7, "Key broker caller could not be verified.");

            var (status, secret) = broker.Redeem(grant, verifiedPeer);
            using (secret)
            {
                if (status == BrokerStatus.Missing)
                    return Fail(3, "API key credential not found.");
                if (secret is null)
                    return Fail(7, "Key broker authorization failed.");

                using var stdout = Console.OpenStandardOutput();
                stdout.Write(secret.Bytes);
                stdout.WriteByte((byte)'\n');
                stdout.Flush();
                return 0;
            }
        }
        catch (SecretDecryptionException)
        {
            return Fail(4, "Failed to decrypt API key credential via DPAPI.");
        }
        catch (SecretTextException ex) when (ex.Error == SecretTextError.EmptyValue)
        {
            return Fail(6, "Empty API key credential.");
        }
        catch (SecretTextException)
        {
            return Fail(5, "Malformed API key credential blob.");
        }
        catch (Exception)
        {
            return Fail(7, "Key broker operation failed.");
        }
    }

    private static int Fail(int exitCode, string message)
    {
        Console.Error.WriteLine($"Error: {message}");
        return exitCode;
    }

    private static AppPaths GetInstalledPaths()
    {
        var directory = Path.GetDirectoryName(Environment.ProcessPath);
        if (directory is null || !string.Equals(Path.GetFileName(directory), "broker", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The managed broker installation path is invalid.");
        return new AppPaths(root: Path.GetDirectoryName(directory)!);
    }

    private static bool IsRevision(string? revision)
    {
        if (revision is null)
            return false;
        if (revision.StartsWith("v2:", StringComparison.Ordinal))
            return Guid.TryParseExact(revision.AsSpan(3), "N", out _);
        return revision.StartsWith("legacy:", StringComparison.Ordinal) &&
               long.TryParse(revision.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    private static string? ReadOption(string[] args, string option, out bool specified)
    {
        specified = true;
        for (var index = 0; index < args.Length; index++)
        {
            if (string.Equals(args[index], option, StringComparison.OrdinalIgnoreCase))
                return index + 1 < args.Length ? args[index + 1] : null;
            if (args[index].StartsWith(option + "=", StringComparison.OrdinalIgnoreCase))
                return args[index][(option.Length + 1)..];
        }
        specified = false;
        return null;
    }
}

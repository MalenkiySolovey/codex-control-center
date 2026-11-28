using System.Diagnostics.CodeAnalysis;
using Credential.VaultKit.Totp;
using VaultTotpSecret = Credential.VaultKit.Totp.TotpSecret;

namespace CodexSwitcher.Core.Security.Totp;

public enum TotpAlgorithm { Sha1, Sha256, Sha512 }

public readonly record struct TotpCode(string Code, int SecondsRemaining, int Period)
{
    public string Formatted =>
        Code.Length == 6 ? $"{Code[..3]} {Code[3..]}"
        : Code.Length == 8 ? $"{Code[..4]} {Code[4..]}"
        : Code;

    public override string ToString() => "[TOTP code]";
}

/// <summary>Exposes credential metadata and presentation values for the 2FA UI.</summary>
public sealed class TotpSecret : IDisposable
{
    private readonly VaultTotpSecret _secret;

    internal TotpSecret(VaultTotpSecret secret) => _secret = secret;

    public int Digits => _secret.Digits;
    public int Period => _secret.Period;
    public TotpAlgorithm Algorithm => (TotpAlgorithm)_secret.Algorithm;
    public string? Label => _secret.Label;
    public string? Issuer => _secret.Issuer;

    public TotpCode Compute(DateTimeOffset now)
    {
        var code = _secret.Compute(now);
        return new TotpCode(code.Code, code.SecondsRemaining, code.Period);
    }

    public void Dispose() => _secret.Dispose();
}

public static class Totp
{
    public const int DefaultDigits = TotpProvisioning.DefaultDigits;
    public const int DefaultPeriod = TotpProvisioning.DefaultPeriod;

    public static bool TryParse(string? input, [NotNullWhen(true)] out TotpSecret? secret, out string? error)
    {
        if (TotpProvisioning.TryParse(input, out var parsed, out var failure))
        {
            secret = new TotpSecret(parsed);
            error = null;
            return true;
        }

        secret = null;
        error = failure switch
        {
            TotpParseError.Missing => "Cole a chave secreta do 2FA.",
            TotpParseError.InvalidUri => "URI otpauth inválida.",
            TotpParseError.UnsupportedType => "Somente 2FA por tempo (TOTP) é suportado.",
            TotpParseError.MissingSeed => "A URI otpauth não contém uma chave secreta.",
            _ => "Chave secreta inválida. Verifique se copiou a chave completa (Base32).",
        };
        return false;
    }

    public static bool TryValidate(string? input, out string? error)
    {
        var valid = TryParse(input, out var secret, out error);
        secret?.Dispose();
        return valid;
    }
}

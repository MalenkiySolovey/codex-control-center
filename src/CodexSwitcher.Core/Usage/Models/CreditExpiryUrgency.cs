namespace CodexSwitcher.Core.Usage.Models;

/// <summary>
/// Urgency classification for reset-credit expiration display.
/// </summary>
public enum CreditExpiryUrgency
{
    Normal = 0,    // > 7 days remaining
    Warning = 1,   // <= 7 days remaining
    Critical = 2,  // <= 24 hours remaining
    Expired = 3,   // expiry timestamp has passed
}

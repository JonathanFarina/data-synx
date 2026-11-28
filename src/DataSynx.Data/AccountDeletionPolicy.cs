namespace DataSynx.Data;

/// <summary>When a deleted account goes (F-3.9, D-69).</summary>
public static class AccountDeletionPolicy
{
    /// <summary>
    /// How long after asking an account is deleted. Until then it can be kept by signing in; its devices are signed out
    /// and its shares and links paused.
    /// </summary>
    public static readonly TimeSpan GracePeriod = TimeSpan.FromDays(7);

    /// <summary>How long before the deletion the reminder email goes out.</summary>
    public static readonly TimeSpan ReminderBefore = TimeSpan.FromDays(1);

    /// <summary>How long the token a sign-in gets for keeping the account lasts.</summary>
    public static readonly TimeSpan KeepTokenLifetime = TimeSpan.FromMinutes(15);

    /// <summary>When an account that asked at <paramref name="requestedAt"/> is deleted.</summary>
    public static DateTimeOffset DeletesAt(DateTimeOffset requestedAt) => requestedAt + GracePeriod;
}

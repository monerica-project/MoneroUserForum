using MoneroUserForum.Data.Identity;
using MoneroUserForum.Services.Pgp;

namespace MoneroUserForum.Web.Support;

/// <summary>
/// Account recovery for members who lost their password but still hold their verified PGP key:
/// the password-reset link is encrypted to that key, so only the key's owner can read and use it.
/// </summary>
public static class PgpRecovery
{
    /// <summary>Only a key the member proved they control (decrypted our code) can recover the account.</summary>
    public static bool CanRecover(AppUser? user) =>
        user is not null
        && !user.IsDeleted
        && user.PgpVerifiedAtUtc is not null
        && !string.IsNullOrWhiteSpace(user.PgpPublicKey);

    public static string Letter(string username, string resetLink) =>
        $"Monero User Forum password reset for {username}\n\n"
        + $"Open this link to choose a new password:\n\n{resetLink}\n\n"
        + "It stops working once your password is changed. If you didn't ask for this, ignore it.\n";

    /// <summary>The reset letter encrypted to the member's verified key, or null if the key can't receive messages.</summary>
    public static string? EncryptLetter(AppUser user, string resetLink)
    {
        if (!CanRecover(user))
        {
            return null;
        }

        try
        {
            return PgpTools.EncryptTo(user.PgpPublicKey!, Letter(user.UserName ?? string.Empty, resetLink));
        }
        catch (Exception)
        {
            return null;
        }
    }
}

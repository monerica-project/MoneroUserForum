using MoneroUserForum.Data.Identity;
using MoneroUserForum.Services.Pgp;
using MoneroUserForum.Web.Support;
using Xunit;

namespace MoneroUserForum.Tests;

public class PgpRecoveryTests
{
    private static string Fx(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static AppUser User(string? keyFile, bool verified = true, bool deleted = false) => new()
    {
        UserName = "wizard",
        PgpPublicKey = keyFile is null ? null : Fx(keyFile),
        PgpVerifiedAtUtc = verified ? DateTime.UtcNow : null,
        IsDeleted = deleted,
    };

    [Fact]
    public void Only_a_verified_key_on_a_live_account_can_recover()
    {
        Assert.True(PgpRecovery.CanRecover(User("alice.pub.asc")));
        Assert.False(PgpRecovery.CanRecover(User("alice.pub.asc", verified: false)));
        Assert.False(PgpRecovery.CanRecover(User("alice.pub.asc", deleted: true)));
        Assert.False(PgpRecovery.CanRecover(User(null)));
        Assert.False(PgpRecovery.CanRecover(null));
    }

    [Fact]
    public void Reset_link_is_encrypted_not_in_plain_text()
    {
        var user = User("alice.pub.asc");
        const string link = "https://monerouserforum.com/account/reset-password?userId=48&token=SECRET-TOKEN";
        var armored = PgpRecovery.EncryptLetter(user, link);

        Assert.NotNull(armored);
        Assert.StartsWith("-----BEGIN PGP MESSAGE-----", armored);
        Assert.DoesNotContain("SECRET-TOKEN", armored);

        var keyIds = PgpTools.ReadPublicKey(user.PgpPublicKey, out _)!.KeyIds;
        Assert.Equal(PgpMessageCheck.Ok, PgpTools.CheckMessage(armored, keyIds));
    }

    [Fact]
    public void Unverified_key_gets_nothing()
    {
        Assert.Null(PgpRecovery.EncryptLetter(User("alice.pub.asc", verified: false), "https://x/reset"));
    }
}

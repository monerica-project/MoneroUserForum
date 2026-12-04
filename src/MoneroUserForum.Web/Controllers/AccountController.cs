using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MoneroUserForum.Data;
using MoneroUserForum.Data.Identity;
using MoneroUserForum.Services.Email;
using MoneroUserForum.Services.Pgp;
using MoneroUserForum.Services.Reputation;
using MoneroUserForum.Web.Models.Account;
using MoneroUserForum.Web.Support;

namespace MoneroUserForum.Web.Controllers;

[Route("account")]
public class AccountController : Controller
{
    private readonly UserManager<AppUser> users;
    private readonly SignInManager<AppUser> signIn;
    private readonly IEmailSender email;
    private readonly AppDbContext db;

    public AccountController(UserManager<AppUser> users, SignInManager<AppUser> signIn, IEmailSender email, AppDbContext db)
    {
        this.users = users;
        this.signIn = signIn;
        this.email = email;
        this.db = db;
    }

    /// <summary>Member-facing page: which features are unlocked and, for the time-gated ones, when.</summary>
    [HttpGet("unlocks")]
    [Authorize]
    public async Task<IActionResult> Unlocks()
    {
        var user = await this.users.GetUserAsync(this.User);
        if (user is null)
        {
            return this.Challenge();
        }

        var now = DateTime.UtcNow;
        var postCount = await this.db.Posts.CountAsync(p => p.AuthorId == user.Id && !p.IsDeleted);

        return this.View(new MemberUnlocksViewModel
        {
            IsApproved = user.IsApproved,
            ApprovedAtUtc = user.ApprovedAtUtc,
            CreatedAtUtc = user.CreatedAtUtc,
            NowUtc = now,
            PostCount = postCount,
            Reputation = ReputationCalculator.Compute(user.CreatedAtUtc, postCount, now),
            CanPostImages = MemberPerks.CanPostImages(user.IsApproved, user.ApprovedAtUtc, now),
            ImageUnlockUtc = MemberPerks.ImagePostingUnlockUtc(user.IsApproved, user.ApprovedAtUtc),
        });
    }

    // ---- Register -------------------------------------------------------

    private void SetCaptcha()
    {
        var (question, answer) = MoneroUserForum.Web.Support.SignupGuard.NewQuestion();
        this.HttpContext.Session.SetInt32("captcha", answer);
        this.HttpContext.Session.SetString("captcha" + "_at", DateTime.UtcNow.Ticks.ToString());
        this.ViewBag.Captcha = question;
    }

    [HttpGet("register")]
    public IActionResult Register()
    {
        this.SetCaptcha();
        return this.View(new RegisterViewModel());
    }

    [HttpPost("register")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Register(RegisterViewModel model)
    {
        // Spam-filter: the answer must match the sum stored in session at GET time.
        var expected = this.HttpContext.Session.GetInt32("captcha");
        // Answers that arrive faster than a person can read the form are treated as wrong.
        var issuedAt = long.TryParse(this.HttpContext.Session.GetString("captcha" + "_at"), out var ticks) ? new DateTime(ticks, DateTimeKind.Utc) : DateTime.UtcNow;
        var tooFast = DateTime.UtcNow - issuedAt < MoneroUserForum.Web.Support.SignupGuard.MinimumFillTime;
        if (tooFast || expected is null || !int.TryParse((model.CaptchaAnswer ?? string.Empty).Trim(), out var ans) || ans != expected.Value)
        {
            this.ModelState.AddModelError(nameof(model.CaptchaAnswer), "Incorrect — please solve the sum shown.");
        }

        if (!this.ModelState.IsValid)
        {
            this.SetCaptcha();
            return this.View(model);
        }

        // Scripted sign-ups: refuse probe/test wording and test email domains, and cap how many
        // new accounts can be requested per hour site-wide.
        var guard = this.HttpContext.RequestServices.GetRequiredService<MoneroUserForum.Web.Support.SignupGuard>();
        if (MoneroUserForum.Web.Support.SignupGuard.LooksAutomated(model.JoinNote)
            || MoneroUserForum.Web.Support.SignupGuard.LooksAutomated(model.Username)
            || MoneroUserForum.Web.Support.SignupGuard.IsThrowawayTestEmail(model.Email))
        {
            this.ModelState.AddModelError(string.Empty, MoneroUserForum.Web.Support.SignupGuard.RefusedMessage);
            this.SetCaptcha();
            return this.View(model);
        }

        if (!guard.TryCount("register", MoneroUserForum.Web.Support.SignupGuard.RegistrationsPerHour, MoneroUserForum.Web.Support.SignupGuard.VisitorKey(this.HttpContext), MoneroUserForum.Web.Support.SignupGuard.RegistrationsPerVisitorPerHour))
        {
            this.ModelState.AddModelError(string.Empty, MoneroUserForum.Web.Support.SignupGuard.BusyMessage);
            this.SetCaptcha();
            return this.View(model);
        }

        var normalized = model.Username.Trim().ToLowerInvariant();
        if (await this.users.FindByNameAsync(normalized) is not null)
        {
            this.ModelState.AddModelError(nameof(model.Username), "That username is taken.");
            this.SetCaptcha();
            return this.View(model);
        }

        var now = DateTime.UtcNow;
        var user = new AppUser
        {
            UserName = normalized,
            DisplayName = model.Username.Trim(),
            Email = string.IsNullOrWhiteSpace(model.Email) ? null : model.Email.Trim(),
            JoinNote = model.JoinNote.Trim(),
            IsApproved = false,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };

        var result = await this.users.CreateAsync(user, model.Password);
        if (!result.Succeeded)
        {
            foreach (var e in result.Errors)
            {
                this.ModelState.AddModelError(string.Empty, e.Description);
            }

            this.SetCaptcha();
            return this.View(model);
        }

        await this.users.AddToRoleAsync(user, Roles.Member);
        await this.signIn.SignInAsync(user, isPersistent: true);
        return this.RedirectToAction(nameof(this.Pending));
    }

    private bool IsFetch() =>
        string.Equals(this.Request.Headers["X-Requested-With"], "fetch", StringComparison.OrdinalIgnoreCase);

    [HttpGet("pending")]
    public IActionResult Pending() => this.View();

    // ---- Login / logout -------------------------------------------------

    [HttpGet("login")]
    public IActionResult Login(string? returnUrl = null)
        => this.View(new LoginViewModel { ReturnUrl = returnUrl });

    [HttpPost("login")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(LoginViewModel model)
    {
        if (!this.ModelState.IsValid)
        {
            return this.View(model);
        }

        // Sign-in attempts are limited per visitor and for the whole site, so nobody can guess
        // passwords at speed or keep someone else's account locked by hammering it.
        var loginGuard = this.HttpContext.RequestServices.GetRequiredService<MoneroUserForum.Web.Support.SignupGuard>();
        var loginVisitor = MoneroUserForum.Web.Support.SignupGuard.VisitorKey(this.HttpContext);

        // Every attempt takes a slot up front (so a burst of parallel guesses cannot slip past
        // the limit), and a successful sign-in gives its slot back below. Only failures end up
        // counted, so ordinary sign-ins cannot use up an allowance that other visitors share.
        if (!loginGuard.TryCount("login", 300, loginVisitor, 12))
        {
            const string busy = "Too many sign-in attempts. Please wait a while and try again.";
            this.ModelState.AddModelError(string.Empty, busy);
            return this.IsFetch() ? this.BadRequest(new { ok = false, error = busy }) : this.View(model);
        }

        var normalized = model.Username.Trim().ToLowerInvariant();
        var user = await this.users.FindByNameAsync(normalized);
        if (user is null || user.IsDeleted)
        {
            this.ModelState.AddModelError(string.Empty, "Invalid username or password.");
            return this.IsFetch()
                ? this.BadRequest(new { ok = false, error = "Invalid username or password." })
                : this.View(model);
        }

        var result = await this.signIn.PasswordSignInAsync(user, model.Password, model.RememberMe, lockoutOnFailure: true);
        if (!result.Succeeded)
        {
            // One message for every failure, so the page doesn't reveal which accounts exist.
            var msg = "Invalid username or password. After several wrong tries an account is locked for a few minutes.";
            this.ModelState.AddModelError(string.Empty, msg);
            return this.IsFetch() ? this.BadRequest(new { ok = false, error = msg }) : this.View(model);
        }

        loginGuard.GiveBack("login", loginVisitor);
        user.LastLoginAtUtc = DateTime.UtcNow;
        await this.users.UpdateAsync(user);

        var redirect = !string.IsNullOrEmpty(model.ReturnUrl) && this.Url.IsLocalUrl(model.ReturnUrl)
            ? model.ReturnUrl
            : this.Url.Action("Index", "Home");

        // The old browser-encryption key blobs are no longer handed out here (messages are PGP now).
        if (this.IsFetch())
        {
            return this.Json(new { ok = true, redirect });
        }

        return this.Redirect(redirect!);
    }

    [HttpPost("logout")]
    [ValidateAntiForgeryToken]
    [Authorize]
    public async Task<IActionResult> Logout()
    {
        await this.signIn.SignOutAsync();
        return this.RedirectToAction("Index", "Home");
    }

    [HttpGet("denied")]
    public IActionResult Denied() => this.View();

    // ---- Settings -------------------------------------------------------

    [HttpGet("settings")]
    [Authorize]
    public async Task<IActionResult> Settings()
    {
        var user = await this.users.GetUserAsync(this.User);
        if (user is null)
        {
            return this.Challenge();
        }

        this.ViewBag.Email = user.Email;
        this.ViewBag.HasEmail = !string.IsNullOrWhiteSpace(user.Email);
        this.ViewBag.EmailNotificationsEnabled = user.EmailNotificationsEnabled;
        return this.View();
    }

    [HttpPost("email-notifications")]
    [ValidateAntiForgeryToken]
    [Authorize]
    public async Task<IActionResult> SetEmailNotifications(bool enabled)
    {
        var user = await this.users.GetUserAsync(this.User);
        if (user is null)
        {
            return this.Challenge();
        }

        if (enabled && string.IsNullOrWhiteSpace(user.Email))
        {
            this.TempData["Error"] = "Add an email address first, then turn on email notifications.";
            return this.RedirectToAction(nameof(this.Settings));
        }

        user.EmailNotificationsEnabled = enabled;
        user.UpdatedAtUtc = DateTime.UtcNow;
        await this.users.UpdateAsync(user);
        this.TempData["Message"] = enabled ? "Email notifications turned on." : "Email notifications turned off.";
        return this.RedirectToAction(nameof(this.Settings));
    }

    [HttpPost("change-password")]
    [ValidateAntiForgeryToken]
    [Authorize]
    public async Task<IActionResult> ChangePassword(ChangePasswordViewModel model)
    {
        var user = await this.users.GetUserAsync(this.User);
        if (user is null)
        {
            return this.Challenge();
        }

        if (!this.ModelState.IsValid)
        {
            return this.View(nameof(this.Settings), model);
        }

        var result = await this.users.ChangePasswordAsync(user, model.CurrentPassword, model.NewPassword);
        if (!result.Succeeded)
        {
            foreach (var e in result.Errors)
            {
                this.ModelState.AddModelError(string.Empty, e.Description);
            }

            return this.View(nameof(this.Settings), model);
        }

        await this.signIn.RefreshSignInAsync(user);
        this.TempData["Message"] = "Password changed.";
        return this.RedirectToAction(nameof(this.Settings));
    }

    /// <summary>Retired: the old browser-encryption recovery page. Private messages are PGP now.</summary>
    [HttpGet("recover-keys")]
    [Authorize]
    public IActionResult RecoverKeys() => this.RedirectToAction(nameof(this.Settings));

    [HttpPost("change-username")]
    [ValidateAntiForgeryToken]
    [Authorize]
    public async Task<IActionResult> ChangeUsername(ChangeUsernameViewModel model)
    {
        var user = await this.users.GetUserAsync(this.User);
        if (user is null)
        {
            return this.Challenge();
        }

        if (!await this.users.CheckPasswordAsync(user, model.CurrentPassword))
        {
            this.TempData["Error"] = "Current password is incorrect.";
            return this.RedirectToAction(nameof(this.Settings));
        }

        var normalized = model.NewUsername.Trim().ToLowerInvariant();
        var existing = await this.users.FindByNameAsync(normalized);
        if (existing is not null && existing.Id != user.Id)
        {
            this.TempData["Error"] = "That username is taken.";
            return this.RedirectToAction(nameof(this.Settings));
        }

        user.DisplayName = model.NewUsername.Trim();
        user.UpdatedAtUtc = DateTime.UtcNow;
        var setName = await this.users.SetUserNameAsync(user, normalized);
        if (!setName.Succeeded)
        {
            this.TempData["Error"] = string.Join(" ", setName.Errors.Select(e => e.Description));
            return this.RedirectToAction(nameof(this.Settings));
        }

        await this.users.UpdateAsync(user);
        await this.signIn.RefreshSignInAsync(user);
        this.TempData["Message"] = "Username changed.";
        return this.RedirectToAction(nameof(this.Settings));
    }

    [HttpPost("set-email")]
    [ValidateAntiForgeryToken]
    [Authorize]
    public async Task<IActionResult> SetEmail(SetEmailViewModel model)
    {
        var user = await this.users.GetUserAsync(this.User);
        if (user is null)
        {
            return this.Challenge();
        }

        // The email is where password-reset links go, so changing it needs the current password.
        if (string.IsNullOrEmpty(model.CurrentPassword) || !await this.users.CheckPasswordAsync(user, model.CurrentPassword))
        {
            this.TempData["Error"] = "Enter your current password to change your email.";
            return this.RedirectToAction(nameof(this.Settings));
        }

        await this.users.SetEmailAsync(user, string.IsNullOrWhiteSpace(model.Email) ? null : model.Email.Trim());
        this.TempData["Message"] = "Email updated.";
        return this.RedirectToAction(nameof(this.Settings));
    }

    // Dedicated confirmation page — reached via a link on Settings, so deleting an account is a
    // deliberate two-step action rather than a button someone can hit in a moment of frustration.
    [HttpGet("delete")]
    [Authorize]
    public IActionResult DeleteAccount() => this.View(new DeleteAccountViewModel());

    [HttpPost("delete")]
    [ValidateAntiForgeryToken]
    [Authorize]
    public async Task<IActionResult> DeleteAccount(DeleteAccountViewModel model)
    {
        var user = await this.users.GetUserAsync(this.User);
        if (user is null)
        {
            return this.Challenge();
        }

        if (!model.Confirm || !await this.users.CheckPasswordAsync(user, model.CurrentPassword))
        {
            this.TempData["Error"] = "Confirm the box and enter your current password to delete your account.";
            return this.RedirectToAction(nameof(this.DeleteAccount));
        }

        // Soft-delete: keeps threads intact but hides the member and all their posts.
        user.IsDeleted = true;
        user.UpdatedAtUtc = DateTime.UtcNow;
        await this.users.UpdateAsync(user);
        await this.signIn.SignOutAsync();
        this.TempData["Message"] = "Your account was deleted and your posts hidden.";
        return this.RedirectToAction("Index", "Home");
    }

    // ---- Password reset (only usable if the account has an email) --------

    [HttpGet("forgot-password")]
    public IActionResult ForgotPassword() => this.View(new ForgotPasswordViewModel());

    [HttpPost("forgot-password")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordViewModel model)
    {
        if (!this.ModelState.IsValid)
        {
            return this.View(model);
        }

        // Reset emails are limited so the form can't be used to flood someone's inbox
        // (14 were sent to the admin by a scanner on 2026-11-16): one per account every 30
        // minutes, three per visitor per hour, ten per hour for the whole site. The page shows
        // the same "sent" message either way.
        var resetGuard = this.HttpContext.RequestServices.GetRequiredService<MoneroUserForum.Web.Support.SignupGuard>();
        var resetName = model.Username.Trim().ToLowerInvariant();
        var mayEmail = resetGuard.TryCount("reset-mail|" + resetName, 2)
            && resetGuard.TryCount("reset-mail", 10, MoneroUserForum.Web.Support.SignupGuard.VisitorKey(this.HttpContext), 3);

        var user = mayEmail ? await this.users.FindByNameAsync(resetName) : null;
        if (user is not null && !user.IsDeleted && !string.IsNullOrWhiteSpace(user.Email) && this.email.IsConfigured)
        {
            var token = await this.users.GeneratePasswordResetTokenAsync(user);
            var encoded = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
            // Built from the configured site URL, never the request's Host header: a forged Host
            // would otherwise put the attacker's address (and the reset token) into the email.
            var emailOptions = this.HttpContext.RequestServices.GetRequiredService<IOptions<EmailOptions>>().Value;
            var link = $"{SiteLinks.BaseUrl(this.Request, emailOptions)}/account/reset-password"
                + $"?userId={user.Id}&token={Uri.EscapeDataString(encoded)}";

            await this.email.SendAsync(
                user.Email!,
                "Reset your Monero User Forum password",
                $"Reset your password using this link:\n\n{link}\n\nIf you didn't request this, ignore this email.");
        }

        // Always show the same message (don't reveal whether an account/email exists).
        this.ViewBag.Sent = true;
        return this.View(model);
    }

    // ---- Recovery with a verified PGP key (accounts without an email) ------

    [HttpGet("recover-pgp")]
    public IActionResult RecoverPgp() => this.View(new ForgotPasswordViewModel());

    [HttpPost("recover-pgp")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RecoverPgp(ForgotPasswordViewModel model)
    {
        if (!this.ModelState.IsValid)
        {
            return this.View(model);
        }

        // Each request makes a new reset token, so they are capped: three per account and five
        // per visitor every hour, thirty an hour for the whole site.
        var guard = this.HttpContext.RequestServices.GetRequiredService<MoneroUserForum.Web.Support.SignupGuard>();
        var name = model.Username.Trim().ToLowerInvariant();
        if (!guard.TryCount("pgp-recover|" + name, 3)
            || !guard.TryCount("pgp-recover", 30, MoneroUserForum.Web.Support.SignupGuard.VisitorKey(this.HttpContext), 5))
        {
            this.ModelState.AddModelError(string.Empty, "Too many attempts. Please wait an hour and try again.");
            return this.View(model);
        }

        var user = await this.users.FindByNameAsync(name);
        if (!PgpRecovery.CanRecover(user))
        {
            this.ModelState.AddModelError(string.Empty, "That account has no verified PGP key, so it can't be recovered this way. Contact an admin.");
            return this.View(model);
        }

        var token = await this.users.GeneratePasswordResetTokenAsync(user!);
        var encoded = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));

        // Built from the configured site URL, never the request's Host header.
        var emailOptions = this.HttpContext.RequestServices.GetRequiredService<IOptions<EmailOptions>>().Value;
        var link = $"{SiteLinks.BaseUrl(this.Request, emailOptions)}/account/reset-password"
            + $"?userId={user!.Id}&token={Uri.EscapeDataString(encoded)}";

        var armored = PgpRecovery.EncryptLetter(user, link);
        if (armored is null)
        {
            this.ModelState.AddModelError(string.Empty, "The PGP key on that account can't receive encrypted messages. Contact an admin.");
            return this.View(model);
        }

        this.ViewBag.Encrypted = armored;
        this.ViewBag.Fingerprint = PgpTools.FormatFingerprint(user.PgpFingerprint);
        return this.View(model);
    }

    [HttpGet("reset-password")]
    public IActionResult ResetPassword(string userId, string token)
        => this.View(new ResetPasswordViewModel { UserId = userId, Token = token });

    [HttpPost("reset-password")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetPassword(ResetPasswordViewModel model)
    {
        if (!this.ModelState.IsValid)
        {
            return this.View(model);
        }

        // Guessing at reset links is capped per visitor and for the whole site.
        var attemptGuard = this.HttpContext.RequestServices.GetRequiredService<MoneroUserForum.Web.Support.SignupGuard>();
        if (!attemptGuard.TryCount("reset-attempt", 30, MoneroUserForum.Web.Support.SignupGuard.VisitorKey(this.HttpContext), 5))
        {
            this.ModelState.AddModelError(string.Empty, "Too many attempts. Please wait an hour and use the newest link from your email.");
            return this.View(model);
        }

        var user = await this.users.FindByIdAsync(model.UserId);
        string token;
        try
        {
            token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(model.Token));
        }
        catch (FormatException)
        {
            token = string.Empty;
        }

        if (user is null || token.Length == 0)
        {
            // Unknown account or a damaged link: say so plainly instead of claiming success.
            this.ModelState.AddModelError(string.Empty, "This reset link is not valid. Request a new one.");
            return this.View(model);
        }

        var result = await this.users.ResetPasswordAsync(user, token, model.NewPassword);
        if (!result.Succeeded)
        {
            foreach (var e in result.Errors)
            {
                this.ModelState.AddModelError(string.Empty, e.Description);
            }

            return this.View(model);
        }

        this.TempData["Message"] = "Password reset. You can now sign in.";
        return this.RedirectToAction(nameof(this.Login));
    }
}

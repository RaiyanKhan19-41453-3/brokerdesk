using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using BrokerDesk.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Web.Controllers;

[Authorize]
public class AccountController(SignInManager<ApplicationUser> signIn, UserManager<ApplicationUser> users, AppDbContext db, NotificationService notifications, ITenantContext tenantContext, ILogger<AccountController> logger) : Controller
{
    [AllowAnonymous, EnableRateLimiting("auth")]
    public IActionResult Login(string? returnUrl = null)
    {
        ViewData["ReturnUrl"] = returnUrl;
        return View(new LoginViewModel());
    }

    [HttpPost, AllowAnonymous, EnableRateLimiting("auth"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(LoginViewModel model, string? returnUrl = null, CancellationToken ct = default)
    {
        if (!ModelState.IsValid) return View(model);
        var user = await users.FindByEmailAsync(model.Email.Trim());
        if (user is null || !user.IsActive)
        {
            logger.LogWarning("Failed login attempt for unknown/inactive account {Email} from {RemoteIp}", model.Email.Trim(), HttpContext.Connection.RemoteIpAddress);
            ModelState.AddModelError(string.Empty, "Invalid email or password.");
            return View(model);
        }
        var result = await signIn.PasswordSignInAsync(user, model.Password, model.RememberMe, lockoutOnFailure: true);
        if (!result.Succeeded)
        {
            logger.LogWarning("Failed login for {Email} from {RemoteIp} (LockedOut={LockedOut}, NotAllowed={NotAllowed})",
                model.Email.Trim(), HttpContext.Connection.RemoteIpAddress, result.IsLockedOut, result.IsNotAllowed);
            // IsNotAllowed covers unconfirmed-email accounts (RequireConfirmedAccount) — safe to
            // surface specifically only after credentials verify against this account.
            var message = result.IsLockedOut ? "This account is locked out. Try again later."
                : result.IsNotAllowed ? "Please confirm your email address (check your inbox for the confirmation link) before signing in."
                : "Invalid email or password.";
            ModelState.AddModelError(string.Empty, message);
            return View(model);
        }
        db.AuditLogs.Add(new AuditLog { TenantId = user.TenantId, ActorUserId = user.Id, ActorName = user.Email, Action = "Auth.Login", EntityType = "ApplicationUser", EntityId = user.Id.ToString() });
        await db.SaveChangesAsync(ct);

        if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl)) return Redirect(returnUrl);
        if (await users.IsInRoleAsync(user, RoleNames.Customer)) return RedirectToAction("Index", "Portal");
        if (await users.IsInRoleAsync(user, RoleNames.PlatformAdministrator)) return RedirectToAction("Index", "Tenants");
        return RedirectToAction("Index", "Home");
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await signIn.SignOutAsync();
        return RedirectToAction(nameof(Login));
    }

    [AllowAnonymous]
    public IActionResult AccessDenied() => View();

    [AllowAnonymous, EnableRateLimiting("auth")]
    public async Task<IActionResult> Register(CancellationToken ct)
    {
        var model = new RegisterViewModel { Tenants = await db.Tenants.AsNoTracking().Where(t => t.IsActive).OrderBy(t => t.Name).ToListAsync(ct) };
        return View(model);
    }

    /// <summary>
    /// Customer self-registration with verified onboarding:
    /// 1) a customer record + INACTIVE, UNCONFIRMED portal account is created (email ownership is
    ///    never claimed until proven); 2) a confirmation link is queued to the supplied email —
    ///    <see cref="ConfirmEmail"/> proves ownership; 3) an agency owner/admin must still activate
    ///    the account in Team administration before sign-in works. This prevents fraudulent
    ///    takeover of an existing customer profile by registering their email first.
    /// Staff accounts are created by administrators only (UsersAdmin matrix).
    /// </summary>
    [HttpPost, AllowAnonymous, EnableRateLimiting("auth"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Register(RegisterViewModel model, CancellationToken ct = default)
    {
        model.Tenants = await db.Tenants.AsNoTracking().Where(t => t.IsActive).OrderBy(t => t.Name).ToListAsync(ct);
        if (!ModelState.IsValid) return View(model);
        var tenantEntity = await db.Tenants.FirstOrDefaultAsync(t => t.Id == model.TenantId && t.IsActive, ct);
        if (tenantEntity is null) { ModelState.AddModelError(nameof(model.TenantId), "Select a valid agency."); return View(model); }
        if (await users.FindByEmailAsync(model.Email.Trim()) is not null)
        {
            // Neutral message: does not confirm whether the email is registered.
            ModelState.AddModelError(string.Empty, "Registration could not be completed with these details. If you already have an account, please sign in.");
            return View(model);
        }
        tenantContext.Set(tenantEntity.Id, null, "registration");
        var customer = new Customer
        {
            TenantId = tenantEntity.Id, Type = CustomerType.Individual, FirstName = model.FirstName.Trim(),
            LastName = model.LastName?.Trim() ?? string.Empty, Email = model.Email.Trim().ToLower(),
            Phone = model.Phone, Status = CustomerStatus.Lead, Source = "Portal registration (pending activation)"
        };
        db.Customers.Add(customer);
        await db.SaveChangesAsync(ct);

        var user = new ApplicationUser
        {
            UserName = model.Email.Trim(), Email = model.Email.Trim(), EmailConfirmed = false,
            FullName = $"{model.FirstName} {model.LastName}".Trim(), TenantId = tenantEntity.Id,
            CustomerId = customer.Id, IsActive = false
        };
        var result = await users.CreateAsync(user, model.Password);
        if (!result.Succeeded)
        {
            foreach (var e in result.Errors) ModelState.AddModelError(string.Empty, e.Description);
            return View(model);
        }
        var roleResult = await users.AddToRoleAsync(user, RoleNames.Customer);
        if (!roleResult.Succeeded)
        {
            await users.DeleteAsync(user);
            db.Customers.Remove(customer);
            await db.SaveChangesAsync(ct);
            ModelState.AddModelError(string.Empty, "Registration could not be completed. Please try again.");
            return View(model);
        }

        var confirmToken = await users.GenerateEmailConfirmationTokenAsync(user);
        var confirmLink = Url.Action(nameof(ConfirmEmail), "Account", new { userId = user.Id, token = confirmToken }, Request.Scheme);
        await notifications.QueueEmailAsync(tenantEntity.Id, user.Id, customer.Id, user.Email,
            "Confirm your BrokerDesk customer account",
            $"Confirm your email address to continue setting up your customer portal account: {confirmLink}\nYour agency will then activate the account before you can sign in.", "ApplicationUser", user.Id, ct);

        // Notify agency owners/admins that an activation decision is pending.
        var ownerRoleIds = await db.Roles.AsNoTracking().Where(r => r.Name == RoleNames.AgencyOwner || r.Name == RoleNames.AgencyAdministrator).Select(r => r.Id).ToListAsync(ct);
        var ownerUserIds = await db.UserRoles.AsNoTracking().Where(ur => ownerRoleIds.Contains(ur.RoleId)).Select(ur => ur.UserId).ToListAsync(ct);
        var owners = await db.Users.AsNoTracking()
            .Where(u => u.TenantId == tenantEntity.Id && u.IsActive && ownerUserIds.Contains(u.Id)).ToListAsync(ct);
        foreach (var owner in owners)
        {
            await notifications.QueueEmailAsync(tenantEntity.Id, owner.Id, null, owner.Email,
                "New customer registration pending activation",
                $"A new customer ({user.Email}) registered at {tenantEntity.Name} and confirmed/awaiting email confirmation. Review and activate the account in BrokerDesk Team administration if they are a genuine customer.", "ApplicationUser", user.Id, ct);
        }
        tenantContext.Clear();
        TempData["Success"] = "Registration received. Check your email to confirm your address; your agency will activate the account, after which you can sign in.";
        return RedirectToAction(nameof(Login));
    }

    /// <summary>Proves email ownership for a pending customer account. Does not by itself activate sign-in (agency activation is separate).</summary>
    [AllowAnonymous]
    public async Task<IActionResult> ConfirmEmail(Guid userId, string token)
    {
        ViewData["Title"] = "Confirm email";
        if (string.IsNullOrWhiteSpace(token)) { ViewData["Result"] = "invalid"; return View(); }
        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null) { ViewData["Result"] = "invalid"; return View(); }
        var result = await users.ConfirmEmailAsync(user, token);
        ViewData["Result"] = result.Succeeded ? "confirmed" : "invalid";
        return View();
    }

    [AllowAnonymous, EnableRateLimiting("auth")]
    public IActionResult ForgotPassword() => View(new ForgotPasswordViewModel());

    [HttpPost, AllowAnonymous, EnableRateLimiting("auth"), ValidateAntiForgeryToken]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordViewModel model, CancellationToken ct = default)
    {
        if (ModelState.IsValid)
        {
            var user = await users.FindByEmailAsync(model.Email.Trim());
            if (user is not null && user.IsActive)
            {
                var token = await users.GeneratePasswordResetTokenAsync(user);
                var link = Url.Action(nameof(ResetPassword), "Account", new { email = user.Email, token = token }, Request.Scheme);
                // Anonymous request: establish the target user's tenant context (from the DB
                // record, never from request input) so the notification write passes the
                // write-side tenant guard — same pattern as Register. Platform admins use the
                // platform bypass context. Without this, QueueEmailAsync threw
                // "Cannot create a tenant record without an agency context" (500) for every
                // password reset (Round-26 finding).
                if (user.TenantId.HasValue)
                    tenantContext.Set(user.TenantId.Value, user.Id, user.Email);
                else
                    tenantContext.Set(null, user.Id, user.Email, isPlatformAdmin: true);
                try
                {
                    await notifications.QueueEmailAsync(user.TenantId ?? Guid.Empty, user.Id, user.CustomerId, user.Email,
                        "Reset your BrokerDesk password",
                        $"Use this link to reset your password (valid for a limited time): {link}", "ApplicationUser", user.Id, ct);
                }
                finally
                {
                    tenantContext.Clear();
                }
            }
        }
        // Always show the same message to avoid account enumeration.
        ViewData["Message"] = "If an account exists for that email, a password reset link has been queued. Check your inbox (Mailpit in local development).";
        return View("ForgotPasswordConfirmation");
    }

    [AllowAnonymous]
    public IActionResult ResetPassword(string email, string token) =>
        View(new ResetPasswordViewModel { Email = email ?? string.Empty, Token = token ?? string.Empty });

    [HttpPost, AllowAnonymous, EnableRateLimiting("auth"), ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetPassword(ResetPasswordViewModel model)
    {
        if (!ModelState.IsValid) return View(model);
        var user = await users.FindByEmailAsync(model.Email.Trim());
        if (user is null)
        {
            ModelState.AddModelError(string.Empty, "Invalid reset link.");
            return View(model);
        }
        var result = await users.ResetPasswordAsync(user, model.Token, model.NewPassword);
        if (!result.Succeeded)
        {
            foreach (var e in result.Errors) ModelState.AddModelError(string.Empty, e.Description);
            return View(model);
        }
        TempData["Success"] = "Password updated. Please sign in.";
        return RedirectToAction(nameof(Login));
    }

    public async Task<IActionResult> Profile()
    {
        var user = await users.GetUserAsync(User);
        if (user is null) return Challenge();
        ViewData["Title"] = "My profile";
        return View(user);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Profile(string fullName, string? phone)
    {
        var user = await users.GetUserAsync(User);
        if (user is null) return Challenge();
        if (!string.IsNullOrWhiteSpace(fullName))
        {
            user.FullName = fullName.Trim();
            user.PhoneNumber = phone;
            await users.UpdateAsync(user);
            TempData["Success"] = "Profile updated.";
        }
        return RedirectToAction(nameof(Profile));
    }
}

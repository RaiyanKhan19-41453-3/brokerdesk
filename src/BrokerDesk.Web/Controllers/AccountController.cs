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
public class AccountController(SignInManager<ApplicationUser> signIn, UserManager<ApplicationUser> users, AppDbContext db, NotificationService notifications, ITenantContext tenantContext) : Controller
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
            ModelState.AddModelError(string.Empty, "Invalid email or password.");
            return View(model);
        }
        var result = await signIn.PasswordSignInAsync(user, model.Password, model.RememberMe, lockoutOnFailure: true);
        if (!result.Succeeded)
        {
            ModelState.AddModelError(string.Empty, result.IsLockedOut ? "This account is locked out. Try again later." : "Invalid email or password.");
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

    /// <summary>Customer self-registration: creates a customer record and a portal login inside the chosen agency. Staff accounts are created by administrators only.</summary>
    [HttpPost, AllowAnonymous, EnableRateLimiting("auth"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Register(RegisterViewModel model, CancellationToken ct = default)
    {
        model.Tenants = await db.Tenants.AsNoTracking().Where(t => t.IsActive).OrderBy(t => t.Name).ToListAsync(ct);
        if (!ModelState.IsValid) return View(model);
        var tenantEntity = await db.Tenants.FirstOrDefaultAsync(t => t.Id == model.TenantId && t.IsActive, ct);
        if (tenantEntity is null) { ModelState.AddModelError(nameof(model.TenantId), "Select a valid agency."); return View(model); }
        if (await users.FindByEmailAsync(model.Email.Trim()) is not null)
        {
            ModelState.AddModelError(nameof(model.Email), "An account with this email already exists.");
            return View(model);
        }
        tenantContext.Set(tenantEntity.Id, null, "registration");
        var customer = new Customer
        {
            TenantId = tenantEntity.Id, Type = CustomerType.Individual, FirstName = model.FirstName.Trim(),
            LastName = model.LastName?.Trim() ?? string.Empty, Email = model.Email.Trim().ToLower(),
            Phone = model.Phone, Status = CustomerStatus.Lead, Source = "Portal registration"
        };
        db.Customers.Add(customer);
        await db.SaveChangesAsync(ct);

        var user = new ApplicationUser
        {
            UserName = model.Email.Trim(), Email = model.Email.Trim(), EmailConfirmed = true,
            FullName = $"{model.FirstName} {model.LastName}".Trim(), TenantId = tenantEntity.Id,
            CustomerId = customer.Id, IsActive = true
        };
        var result = await users.CreateAsync(user, model.Password);
        if (!result.Succeeded)
        {
            foreach (var e in result.Errors) ModelState.AddModelError(string.Empty, e.Description);
            return View(model);
        }
        await users.AddToRoleAsync(user, RoleNames.Customer);
        tenantContext.Clear();
        await signIn.SignInAsync(user, false);
        TempData["Success"] = "Your customer account has been created. Welcome to BrokerDesk.";
        return RedirectToAction("Index", "Portal");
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
                await notifications.QueueEmailAsync(user.TenantId ?? Guid.Empty, user.Id, user.CustomerId, user.Email,
                    "Reset your BrokerDesk password",
                    $"Use this link to reset your password (valid for a limited time): {link}", "ApplicationUser", user.Id, ct);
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

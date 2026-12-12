using BrokerDesk.Application;
using BrokerDesk.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BrokerDesk.Web.Controllers;

[Authorize]
public class HomeController(DashboardService dashboard, ITenantContext tenantContext) : Controller
{
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        if (User.IsInRole(RoleNames.Customer))
            return RedirectToAction("Index", "Portal");
        var agentScoped = User.IsInRole(RoleNames.Agent);
        var data = await dashboard.GetAsync(agentScoped, agentScoped ? tenantContext.UserId : null, ct);
        ViewData["Title"] = "Dashboard";
        return View(data);
    }

    [AllowAnonymous]
    public IActionResult Error()
    {
        ViewData["Title"] = "Something went wrong";
        return View();
    }
}

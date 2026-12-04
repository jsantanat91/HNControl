using HNControl.Web.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HNControl.Web.Services;

/// <summary>
/// Bloquea el acceso a modulos para Employees segun su PermissionRole.
/// Admin bypass.
/// </summary>
public class ModulePermissionPageFilter : IAsyncPageFilter
{
    private readonly IModuleAccessService _access;
    private readonly IActionAccessService _actions;

    public ModulePermissionPageFilter(IModuleAccessService access, IActionAccessService actions)
    {
        _access = access;
        _actions = actions;
    }

    public Task OnPageHandlerSelectionAsync(PageHandlerSelectedContext context)
        => Task.CompletedTask;

    public async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
    {
        var user = context.HttpContext.User;
        var viewPath = context.ActionDescriptor.ViewEnginePath;
        var request = context.HttpContext.Request;
        var handler = context.HandlerMethod?.MethodInfo?.Name ?? "";
        if (string.Equals(viewPath, "/Clients/Index", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(request.Query["View"], "leads", StringComparison.OrdinalIgnoreCase)
                || handler is "OnPostCreateLeadAsync" or "OnPostConvertLeadToFormalAsync" or "OnPostRevertToLeadAsync"
                || (request.HasFormContentType
                    && string.Equals((await request.ReadFormAsync(context.HttpContext.RequestAborted))["view"], "leads", StringComparison.OrdinalIgnoreCase))))
        {
            context.Result = new NotFoundResult();
            return;
        }

        if (user?.Identity?.IsAuthenticated != true)
        {
            await next();
            return;
        }

        if (AppRoles.IsGlobalAdmin(user))
        {
            await next();
            return;
        }

        var moduleKey = AppModules.FromPagePath(viewPath);

        if (moduleKey == null)
        {
            await next();
            return;
        }

        var allowed = await _access.HasAccessAsync(user, moduleKey);
        if (!allowed)
        {
            context.Result = new ForbidResult();
            return;
        }

        var actionKey = ResolveActionKey(
            moduleKey,
            viewPath,
            context.HttpContext.Request.Method,
            handler);

        if (!string.IsNullOrWhiteSpace(actionKey))
        {
            var hasAction = await _actions.HasActionAsync(user, actionKey);
            if (!hasAction
                && string.Equals(moduleKey, AppModules.Clients, StringComparison.OrdinalIgnoreCase)
                && string.Equals(actionKey, AppActions.ClientsView, StringComparison.OrdinalIgnoreCase)
                && string.Equals(context.HttpContext.Request.Method, "GET", StringComparison.OrdinalIgnoreCase))
            {
                // Para lectura en Clientes, "Ver mis clientes" tambien habilita acceso.
                hasAction = await _actions.HasActionAsync(user, AppActions.ClientsViewOwn);
            }
            if (!hasAction)
            {
                context.Result = new ForbidResult();
                return;
            }
        }

        await next();
    }

    private static string? ResolveActionKey(string moduleKey, string? viewPath, string? method, string? handlerMethodName)
    {
        var isWrite = !string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase);
        var path = viewPath ?? "";
        var handler = handlerMethodName ?? "";

        if (string.Equals(moduleKey, AppModules.Clients, StringComparison.OrdinalIgnoreCase))
        {
            if (path.Contains("/Create", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/Edit", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/Services", StringComparison.OrdinalIgnoreCase))
                return AppActions.ClientsEdit;
            return isWrite ? AppActions.ClientsEdit : AppActions.ClientsView;
        }

        if (string.Equals(moduleKey, AppModules.Projects, StringComparison.OrdinalIgnoreCase))
        {
            if (path.StartsWith("/Projects/Delivery", StringComparison.OrdinalIgnoreCase))
                return isWrite ? AppActions.ProjectsDeliveryEdit : AppActions.ProjectsDeliveryView;

            if (path.Contains("/Create", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/Edit", StringComparison.OrdinalIgnoreCase))
                return AppActions.ProjectsEdit;
            return isWrite ? AppActions.ProjectsEdit : AppActions.ProjectsView;
        }

        if (string.Equals(moduleKey, AppModules.Inventory, StringComparison.OrdinalIgnoreCase))
        {
            if (path.StartsWith("/Admin/Inventory/Approvals", StringComparison.OrdinalIgnoreCase))
                return AppActions.InventoryApprove;

            if (path.StartsWith("/Admin/Inventory", StringComparison.OrdinalIgnoreCase))
                return AppActions.InventoryManage;

            return isWrite ? AppActions.InventoryManage : AppActions.InventoryView;
        }

        if (string.Equals(moduleKey, AppModules.Tickets, StringComparison.OrdinalIgnoreCase))
        {
            if (handler.Contains("Close", StringComparison.OrdinalIgnoreCase))
                return AppActions.TicketsClose;

            return isWrite ? AppActions.TicketsManage : AppActions.TicketsView;
        }

        if (string.Equals(moduleKey, AppModules.Sales, StringComparison.OrdinalIgnoreCase))
            return AppActions.SalesFeasibilityView;

        if (string.Equals(moduleKey, AppModules.Carriers, StringComparison.OrdinalIgnoreCase))
            return isWrite ? AppActions.CarriersManage : AppActions.CarriersView;

        if (string.Equals(moduleKey, AppModules.Monitoring, StringComparison.OrdinalIgnoreCase))
            return isWrite ? AppActions.MonitoringManage : AppActions.MonitoringView;

        if (string.Equals(moduleKey, AppModules.Billing, StringComparison.OrdinalIgnoreCase))
            return AppActions.BillingViewAll;

        return null;
    }
}

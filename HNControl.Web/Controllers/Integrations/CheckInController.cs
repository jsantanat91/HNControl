using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Controllers.Integrations;

/// <summary>Versioned read-only commercial directory. Never serialize domain entities here.</summary>
[ApiController, AllowAnonymous, ServiceFilter(typeof(CheckInIntegrationAuth))]
[Route("api/integrations/checkin/v1"), EnableRateLimiting("checkin-integration")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CheckInController(ApplicationDbContext db) : ControllerBase
{
    public sealed record CustomerDto(Guid Id, string Code, string Name, string Status);
    public sealed record BillingDto(string Status, int PlanCount, int ActivePlanCount, bool HasUnpaidIssuedInvoices, DateTime? LastIssuedAt);
    public sealed record ContractDto(Guid Id, Guid CustomerId, string Reference, Guid ServiceId, string ServiceName,
        string ServiceType, string Status, DateTime? StartDate, DateTime? EndDate, string Branch, BillingDto Billing);

    private IQueryable<Client> Customers => db.Clients.AsNoTracking().Where(x => !x.IsTemporaryLead);
    private sealed record CustomerRecord(Guid Id, string Code, string Name, bool IsActive);
    private static CustomerDto Customer(CustomerRecord client) => new(client.Id, client.Code, client.Name, client.IsActive ? "active" : "inactive");
    private Task<CustomerRecord?> ReadCustomer(Guid id, CancellationToken ct) => Customers.Where(x => x.Id == id)
        .Select(x => new CustomerRecord(x.Id, x.ClientCode, x.Name, x.IsActive)).SingleOrDefaultAsync(ct);

    [HttpGet("capabilities")]
    public IActionResult Capabilities() => Ok(new { apiVersion = 1, service = "HN Control", readOnly = true });

    [HttpGet("customers")]
    public async Task<IActionResult> Search(string? query = null, int page = 1, int pageSize = 20, CancellationToken cancellationToken = default)
    {
        var term = query?.Trim();
        if (term is not { Length: >= 2 and <= 120 })
            return BadRequest(new { message = "Indica de 2 a 120 caracteres para buscar un cliente." });
        if (!ValidPage(page, pageSize)) return InvalidPage();
        term = term.ToLowerInvariant();
        var selected = Customers.Where(x => x.Name.ToLower().Contains(term) || x.ClientCode.ToLower().Contains(term));
        var total = await selected.CountAsync(cancellationToken);
        var items = await selected.OrderBy(x => x.Name).ThenBy(x => x.Id).Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new CustomerDto(x.Id, x.ClientCode, x.Name, x.IsActive ? "active" : "inactive")).ToListAsync(cancellationToken);
        return Ok(new { apiVersion = 1, items, page, pageSize, total, fetchedAt = DateTime.UtcNow });
    }

    [HttpGet("customers/{customerId:guid}/contracts")]
    public async Task<IActionResult> Contracts(Guid customerId, int page = 1, int pageSize = 50, CancellationToken cancellationToken = default)
    {
        if (!ValidPage(page, pageSize)) return InvalidPage();
        var customer = await ReadCustomer(customerId, cancellationToken);
        if (customer == null) return NotFound();
        var selected = db.ClientServiceContracts.AsNoTracking().Where(x => x.ClientId == customerId);
        var total = await selected.CountAsync(cancellationToken);
        var contracts = await selected.OrderBy(x => x.Label).ThenBy(x => x.Id).Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new ContractRecord(x.Id, x.ClientId, x.ContractNumber, x.Label, x.ServiceType,
                x.ContractStartDate, x.ContractEndDate, x.Branch)).ToListAsync(cancellationToken);
        var items = await ProjectContracts(customer, contracts, cancellationToken);
        return Ok(new { apiVersion = 1, customer = Customer(customer), items, page, pageSize, total, fetchedAt = DateTime.UtcNow });
    }

    [HttpGet("customers/{customerId:guid}/contracts/{contractId:guid}")]
    public async Task<IActionResult> Contract(Guid customerId, Guid contractId, CancellationToken cancellationToken = default)
    {
        var customer = await ReadCustomer(customerId, cancellationToken);
        if (customer == null) return NotFound();
        // BOTH identifiers are required: a contract cannot be adopted by a different customer.
        var contract = await db.ClientServiceContracts.AsNoTracking().Where(x => x.Id == contractId && x.ClientId == customerId)
            .Select(x => new ContractRecord(x.Id, x.ClientId, x.ContractNumber, x.Label, x.ServiceType,
                x.ContractStartDate, x.ContractEndDate, x.Branch)).SingleOrDefaultAsync(cancellationToken);
        if (contract == null) return NotFound();
        var items = await ProjectContracts(customer, [contract], cancellationToken);
        return Ok(new { apiVersion = 1, customer = Customer(customer), contract = items.Single(), fetchedAt = DateTime.UtcNow });
    }

    private static bool ValidPage(int page, int pageSize) => page is >= 1 and <= 10000 && pageSize is >= 1 and <= 50;
    private BadRequestObjectResult InvalidPage() => BadRequest(new { message = "Página inválida: page 1–10000 y pageSize 1–50." });
    private sealed record ContractRecord(Guid Id, Guid CustomerId, string Reference, string Name, ClientServiceType Type,
        DateTime? StartDate, DateTime? EndDate, string Branch);

    private async Task<List<ContractDto>> ProjectContracts(CustomerRecord customer, List<ContractRecord> contracts, CancellationToken ct)
    {
        var ids = contracts.Select(x => x.Id).ToList();
        // Reject even inconsistent foreign keys in historic billing data; no cross-customer summaries.
        var plans = await db.BillingInvoicePlans.AsNoTracking().Where(x => x.ClientId == customer.Id
                && x.ClientServiceContractId.HasValue && ids.Contains(x.ClientServiceContractId.Value))
            .Select(x => new { x.ClientServiceContractId, x.Status,
                HasUnpaid = x.Runs.Any(r => r.Status == BillingRunStatus.Sent && r.CfdiStatus == BillingCfdiStatus.Vigente && !r.IsPaid),
                LastIssuedAt = x.Runs.Where(r => r.Status == BillingRunStatus.Sent && r.CfdiStatus == BillingCfdiStatus.Vigente)
                    .Max(r => r.SentAt) }).ToListAsync(ct);
        var today = DateTime.UtcNow.Date;
        return contracts.Select(x =>
        {
            var linkedPlans = plans.Where(p => p.ClientServiceContractId == x.Id).ToList();
            var billingStatus = linkedPlans.Count == 0 ? "not_configured" : linkedPlans.Any(p => p.Status == BillingPlanStatus.Active) ? "active"
                : linkedPlans.Any(p => p.Status == BillingPlanStatus.Paused) ? "paused" : linkedPlans.Any(p => p.Status == BillingPlanStatus.Draft) ? "draft" : "completed";
            var status = !customer.IsActive ? "customer_inactive" : x.EndDate?.Date < today ? "expired"
                : x.StartDate?.Date > today ? "scheduled" : "active";
            return new ContractDto(x.Id, customer.Id, string.IsNullOrWhiteSpace(x.Reference) ? x.Id.ToString() : x.Reference,
                x.Id, x.Name, x.Type.ToString(), status, x.StartDate, x.EndDate, x.Branch,
                new BillingDto(billingStatus, linkedPlans.Count, linkedPlans.Count(p => p.Status == BillingPlanStatus.Active),
                    linkedPlans.Any(p => p.HasUnpaid), linkedPlans.Select(p => p.LastIssuedAt).DefaultIfEmpty().Max()));
        }).ToList();
    }
}

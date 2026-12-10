using System.ComponentModel.DataAnnotations;

namespace HNControl.Web.Models;

public class SalesAuditLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SalesOpportunityId { get; set; }
    public SalesOpportunity? SalesOpportunity { get; set; }

    [MaxLength(80)]
    public string EventType { get; set; } = "";

    [MaxLength(64)]
    public string? UserId { get; set; }

    [MaxLength(180)]
    public string UserName { get; set; } = "";

    public SalesWorkflowStage? PreviousStage { get; set; }
    public SalesWorkflowStage? NewStage { get; set; }

    [MaxLength(2000)]
    public string Details { get; set; } = "";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class BillingAuditLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BillingPlanId { get; set; }
    public BillingInvoicePlan? BillingPlan { get; set; }

    [MaxLength(80)]
    public string EventType { get; set; } = "";

    [MaxLength(64)]
    public string? UserId { get; set; }

    [MaxLength(180)]
    public string UserName { get; set; } = "";

    [MaxLength(1400)]
    public string Details { get; set; } = "";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class EventEmailTemplate
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(80)]
    public string EventKey { get; set; } = "";

    [MaxLength(220)]
    public string SubjectTemplate { get; set; } = "";

    [MaxLength(12000)]
    public string BodyTemplate { get; set; } = "";

    public bool IsActive { get; set; } = true;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class AutomationReminderLog
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(80)]
    public string ReminderType { get; set; } = "";

    public DateTime LogDate { get; set; } = DateTime.UtcNow.Date;
    public DateTime SentAt { get; set; } = DateTime.UtcNow;
}

public class PermissionRoleAction
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid PermissionRoleId { get; set; }
    public PermissionRole? PermissionRole { get; set; }

    [MaxLength(80)]
    public string ActionKey { get; set; } = "";
}

public static class AppActions
{
    public const string ClientsView = "Clients.View";
    public const string ClientsViewOwn = "Clients.ViewOwn";
    public const string ClientsEdit = "Clients.Edit";
    public const string ProjectsView = "Projects.View";
    public const string ProjectsEdit = "Projects.Edit";
    public const string ProjectsInvestmentsView = "Projects.Investments.View";
    public const string ProjectsInvestmentsEdit = "Projects.Investments.Edit";
    public const string ProjectsResellersView = "Projects.Resellers.View";
    public const string ProjectsResellersEdit = "Projects.Resellers.Edit";
    public const string ProjectsDeliveryView = "Projects.Delivery.View";
    public const string ProjectsDeliveryEdit = "Projects.Delivery.Edit";
    public const string InventoryView = "Inventory.View";
    public const string InventoryManage = "Inventory.Manage";
    public const string InventoryApprove = "Inventory.Approve";
    public const string CarriersView = "Carriers.View";
    public const string CarriersManage = "Carriers.Manage";
    public const string CarriersSecretRead = "Carriers.SecretRead";
    public const string MonitoringView = "Monitoring.View";
    public const string MonitoringManage = "Monitoring.Manage";
    public const string TicketsView = "Tickets.View";
    public const string TicketsManage = "Tickets.Manage";
    public const string TicketsClose = "Tickets.Close";
    public const string SalesViewOwn = "Sales.ViewOwn";
    public const string SalesViewAll = "Sales.ViewAll";
    public const string SalesManage = "Sales.Manage";
    public const string SalesDashboardView = "Sales.Dashboard.View";
    public const string SalesFeasibilityView = "Sales.Feasibility.View";
    public const string SalesFeasibilityManage = "Sales.Feasibility.Manage";
    public const string SalesWorkflowMove = "Sales.Workflow.Move";
    public const string SalesWorkflowAssign = "Sales.Workflow.Assign";
    public const string BillingViewOwn = "Billing.ViewOwn";
    public const string BillingViewAll = "Billing.ViewAll";
    public const string BillingManage = "Billing.Manage";
    public const string BillingSend = "Billing.Send";
    public const string SalesQuotesView = "Sales.Quotes.View";
    public const string SalesQuotesManage = "Sales.Quotes.Manage";
    public const string SalesCatalogView = "Sales.Catalog.View";
    public const string SalesCatalogManage = "Sales.Catalog.Manage";
    public const string SalesCallsView = "Sales.Calls.View";
    public const string SalesCallsUse = "Sales.Calls.Use";
    public const string SalesProspectsView = "Sales.Prospects.View";
    public const string SalesProspectsCreate = "Sales.Prospects.Create";
    public const string SalesProspectsEdit = "Sales.Prospects.Edit";
    public const string SalesProspectsConvert = "Sales.Prospects.Convert";
    public const string TemplatesManage = "Templates.Manage";
    public const string EmployeesOrgChartView = "Employees.OrgChart.View";
    public const string EmployeesOrgChartEdit = "Employees.OrgChart.Edit";
    public const string EmployeesOrgChartExport = "Employees.OrgChart.Export";
    public const string SecurityManagementView = "SecurityManagement.View";
    public const string SecurityManagementEdit = "SecurityManagement.Edit";
    public const string SecurityManagementAcceptRisk = "SecurityManagement.AcceptRisk";
    public const string SecurityManagementIncidents = "SecurityManagement.Incidents";
    public const string SecurityManagementApprove = "SecurityManagement.Approve";
    public const string SecurityManagementAudit = "SecurityManagement.Audit";
    public const string EmployeeRecordsView = "EmployeeRecords.View";
    public const string EmployeeRecordsEdit = "EmployeeRecords.Edit";
    public const string EmployeeRecordsRevoke = "EmployeeRecords.Revoke";
    public const string InternalDocumentsGeneralView = "InternalDocuments.General.View";

    private static readonly (string Key, string Label)[] DocumentLibraries =
        [("General", "General"), ("Noc", "Operaciones / NOC"), ("Hr", "Recursos Humanos"), ("Finance", "Finanzas")];

    public static readonly string[] AllKnown =
    [
        ClientsView,
        ClientsViewOwn,
        ClientsEdit,
        ProjectsView,
        ProjectsEdit,
        ProjectsInvestmentsView,
        ProjectsInvestmentsEdit,
        ProjectsResellersView,
        ProjectsResellersEdit,
        ProjectsDeliveryView,
        ProjectsDeliveryEdit,
        InventoryView,
        InventoryManage,
        InventoryApprove,
        CarriersView,
        CarriersManage,
        CarriersSecretRead,
        MonitoringView,
        MonitoringManage,
        TicketsView,
        TicketsManage,
        TicketsClose,
        SalesViewOwn,
        SalesViewAll,
        SalesManage,
        SalesDashboardView,
        SalesFeasibilityView,
        SalesFeasibilityManage,
        SalesWorkflowMove,
        SalesWorkflowAssign,
        BillingViewOwn,
        BillingViewAll,
        BillingManage,
        BillingSend,
        SalesQuotesView,
        SalesQuotesManage,
        SalesCatalogView,
        SalesCatalogManage,
        SalesCallsView,
        SalesCallsUse,
        SalesProspectsView,
        SalesProspectsCreate,
        SalesProspectsEdit,
        SalesProspectsConvert,
        TemplatesManage,
        EmployeesOrgChartView,
        EmployeesOrgChartEdit,
        EmployeesOrgChartExport,
        SecurityManagementView,
        SecurityManagementEdit,
        SecurityManagementAcceptRisk,
        SecurityManagementIncidents,
        SecurityManagementApprove,
        SecurityManagementAudit,
        EmployeeRecordsView,
        EmployeeRecordsEdit,
        EmployeeRecordsRevoke,
        ..DocumentLibraries.SelectMany(l => new[] { $"InternalDocuments.{l.Key}.View", $"InternalDocuments.{l.Key}.Edit", $"InternalDocuments.{l.Key}.Approve" })
    ];

    public static readonly string[] EmployeeDefaults =
    [
        ProjectsView,
        ProjectsInvestmentsView,
        ProjectsResellersView,
        ProjectsDeliveryView,
        CarriersView,
        MonitoringView,
        InventoryView,
        TicketsView,
        SalesViewOwn,
        SalesDashboardView,
        SalesFeasibilityView,
        SalesWorkflowMove,
        SalesCallsView,
        SalesCallsUse,
        BillingViewOwn
        ,EmployeesOrgChartView
    ];

    private static readonly Dictionary<string, string[]> DependencyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        [ClientsEdit] = [ClientsView],
        [ProjectsEdit] = [ProjectsView],
        [ProjectsInvestmentsEdit] = [ProjectsInvestmentsView],
        [ProjectsResellersEdit] = [ProjectsResellersView],
        [ProjectsDeliveryEdit] = [ProjectsDeliveryView],
        [SalesManage] = [SalesViewOwn],
        [SalesDashboardView] = [SalesViewOwn],
        [SalesFeasibilityView] = [SalesViewOwn],
        [SalesFeasibilityManage] = [SalesFeasibilityView],
        [SalesWorkflowMove] = [SalesViewOwn],
        [SalesWorkflowAssign] = [SalesWorkflowMove, SalesViewOwn],
        [SalesQuotesManage] = [SalesQuotesView],
        [SalesCatalogManage] = [SalesCatalogView],
        [SalesCallsView] = [SalesViewOwn],
        [SalesCallsUse] = [SalesCallsView, SalesViewOwn],
        [SalesProspectsCreate] = [SalesProspectsView],
        [SalesProspectsEdit] = [SalesProspectsView],
        [SalesProspectsConvert] = [SalesProspectsEdit, SalesProspectsView],
        [EmployeesOrgChartEdit] = [EmployeesOrgChartView],
        [EmployeesOrgChartExport] = [EmployeesOrgChartView],
        [SecurityManagementEdit] = [SecurityManagementView],
        [SecurityManagementAcceptRisk] = [SecurityManagementView],
        [SecurityManagementIncidents] = [SecurityManagementView],
        [SecurityManagementApprove] = [SecurityManagementView],
        [SecurityManagementAudit] = [SecurityManagementView],
        [EmployeeRecordsEdit] = [EmployeeRecordsView],
        [EmployeeRecordsRevoke] = [EmployeeRecordsView],
        [BillingManage] = [BillingViewOwn],
        [BillingSend] = [BillingManage, BillingViewOwn],
        [InventoryManage] = [InventoryView],
        [InventoryApprove] = [InventoryManage, InventoryView],
        [CarriersManage] = [CarriersView],
        [CarriersSecretRead] = [CarriersView],
        [MonitoringManage] = [MonitoringView],
        [TicketsManage] = [TicketsView],
        [TicketsClose] = [TicketsManage, TicketsView]
    };

    public static List<string> ApplyDependencies(IEnumerable<string> selected)
    {
        var set = new HashSet<string>(
            selected.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()),
            StringComparer.OrdinalIgnoreCase);

        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var key in set.ToList())
            {
                if (!DependencyMap.TryGetValue(key, out var requires))
                {
                    if (!key.StartsWith("InternalDocuments.", StringComparison.OrdinalIgnoreCase)
                        || key.EndsWith(".View", StringComparison.OrdinalIgnoreCase)) continue;
                    requires = [$"{key[..key.LastIndexOf('.')]}.View"];
                }

                foreach (var req in requires)
                {
                    if (set.Add(req))
                        changed = true;
                }
            }
        }

        return set.ToList();
    }

    public static string Label(string key) => key switch
    {
        ClientsView => "Clientes: ver",
        ClientsViewOwn => "Clientes: ver mis clientes",
        ClientsEdit => "Clientes: editar",
        ProjectsView => "Proyectos: ver",
        ProjectsEdit => "Proyectos: editar",
        ProjectsInvestmentsView => "Proyectos/Inversiones: ver",
        ProjectsInvestmentsEdit => "Proyectos/Inversiones: editar",
        ProjectsResellersView => "Proyectos/Reseller: ver",
        ProjectsResellersEdit => "Proyectos/Reseller: editar",
        ProjectsDeliveryView => "Proyectos/Formato de entrega: ver",
        ProjectsDeliveryEdit => "Proyectos/Formato de entrega: editar",
        InventoryView => "Inventario: ver",
        InventoryManage => "Inventario: gestionar",
        InventoryApprove => "Inventario: aprobar",
        CarriersView => "Carriers: ver",
        CarriersManage => "Carriers: gestionar",
        CarriersSecretRead => "Inventario de servicios · copiar credenciales",
        MonitoringView => "Monitoreo: ver",
        MonitoringManage => "Monitoreo: gestionar",
        TicketsView => "Tickets: ver",
        TicketsManage => "Tickets: gestionar",
        TicketsClose => "Tickets: cerrar",
        SalesViewOwn => "Ventas: ver solo lo mio",
        SalesViewAll => "Ventas: ver todo",
        SalesManage => "Ventas: gestion comercial",
        SalesDashboardView => "Ventas/Dashboard: ver",
        SalesFeasibilityView => "Factibilidad: ver",
        SalesFeasibilityManage => "Factibilidad: gestionar",
        SalesWorkflowMove => "Workflow: mover etapas",
        SalesWorkflowAssign => "Workflow: asignar propietario",
        BillingViewOwn => "Facturacion: ver propia",
        BillingViewAll => "Facturacion: ver todo",
        BillingManage => "Facturación: crear facturas, timbrar y enviar",
        BillingSend => "Facturacion: enviar comprobantes",
        SalesQuotesView => "Ventas/Cotizaciones: ver",
        SalesQuotesManage => "Ventas/Cotizaciones: gestionar",
        SalesCatalogView => "Ventas/Catálogo: ver",
        SalesCatalogManage => "Ventas/Catálogo: gestionar",
        SalesCallsView => "Ventas/Llamadas: ver",
        SalesCallsUse => "Ventas/Llamadas: registrar y llamar",
        SalesProspectsView => "Ventas/Prospectos: ver",
        SalesProspectsCreate => "Ventas/Prospectos: crear",
        SalesProspectsEdit => "Ventas/Prospectos: editar",
        SalesProspectsConvert => "Ventas/Prospectos: convertir a cliente",
        TemplatesManage => "Plantillas: administrar",
        EmployeesOrgChartView => "Empleados/Organigrama: ver",
        EmployeesOrgChartEdit => "Empleados/Organigrama: editar",
        EmployeesOrgChartExport => "Empleados/Organigrama: exportar",
        SecurityManagementView => "SGSI · consultar",
        SecurityManagementEdit => "SGSI · administrar registros",
        SecurityManagementAcceptRisk => "SGSI · aceptar riesgos",
        SecurityManagementIncidents => "SGSI · acceder a incidentes restringidos",
        SecurityManagementApprove => "SGSI · aprobar expedientes",
        SecurityManagementAudit => "SGSI · consultar bitácora",
        EmployeeRecordsView => "Expediente laboral · consultar",
        EmployeeRecordsEdit => "Expediente laboral · cargar y verificar",
        EmployeeRecordsRevoke => "Expediente laboral · retirar documentos",
        _ when key.StartsWith("InternalDocuments.", StringComparison.Ordinal) => DocumentLibraryLabel(key),
        _ => key
    };

    private static string DocumentLibraryLabel(string key)
    {
        var parts = key.Split('.');
        if (parts.Length != 3) return key;
        var library = DocumentLibraries.FirstOrDefault(x => x.Key == parts[1]).Label;
        var action = parts[2] switch { "View" => "consultar", "Edit" => "editar", "Approve" => "aprobar", _ => parts[2] };
        return library is null ? key : $"Documentos internos · {library} · {action}";
    }
}

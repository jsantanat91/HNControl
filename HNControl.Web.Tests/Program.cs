using System.IO.Compression;
using System.Xml.Linq;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;

if (args.FirstOrDefault() == "--whatsapp")
{
    var checks = 0;
    await WhatsAppTests.RunAsync((ok, label) => { if (!ok) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); });
    Console.WriteLine($"All {checks} WhatsApp checks passed.");
    return;
}

if (args.FirstOrDefault() == "--checkin-integration")
{
    var checks = 0;
    await CheckInIntegrationTests.RunAsync((ok, label) => { if (!ok) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); });
    Console.WriteLine($"All {checks} Check-In integration checks passed.");
    return;
}

if (args.FirstOrDefault() == "--zoho-contact-sync")
{
    var checks = 0;
    await ZohoContactSyncTests.RunAsync((ok, label) => { if (!ok) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); });
    Console.WriteLine($"All {checks} Zoho contact synchronization checks passed.");
    return;
}

if (args.FirstOrDefault() == "--employee-records")
{
    var checks = 0;
    void Verify(bool ok, string label)
    {
        if (!ok) throw new Exception("FAIL: " + label);
        checks++;
        Console.WriteLine("PASS: " + label);
    }
    await EmployeeRecordStorageTests.RunAsync(Verify);
    await EmployeeRecordWorkflowTests.RunAsync(Verify);
    await EmployeeRecordPhotoTests.RunAsync(Verify);
    await EmployeeRecordPageTests.RunAsync(Verify);
    Console.WriteLine($"All {checks} employee record checks passed.");
    return;
}

if (args.FirstOrDefault() is "--sgsi" or "--sgsi-registry" or "--internal-documents" or "--internal-documents-postgres" or "--sgsi-operations")
{
    var checks = 0;
    void Verify(bool ok, string label)
    {
        if (!ok) throw new Exception("FAIL: " + label);
        checks++;
        Console.WriteLine("PASS: " + label);
    }

    if (args[0] is "--sgsi" or "--sgsi-registry") await SgsiRegistryTests.RunAsync(Verify);
    if (args[0] is "--sgsi" or "--internal-documents") await InternalDocumentsTests.RunAsync(Verify);
    if (args[0] == "--internal-documents-postgres") await InternalDocumentsTests.RunPostgresAsync(Verify);
    if (args[0] is "--sgsi" or "--sgsi-operations") await SgsiOperationsTests.RunAsync(Verify);
    if (args[0] == "--sgsi") await SgsiFoundationTests.RunAsync(Verify);
    Console.WriteLine($"All {checks} SGSI checks passed.");
    return;
}

if (args.FirstOrDefault() == "--project-reminders")
{
    var checks = 0;
    await ProjectReminderTests.RunAsync((ok, label) => { if (!ok) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); });
    Console.WriteLine($"All {checks} project reminder checks passed.");
    return;
}

if (args.FirstOrDefault() == "--project-handover")
{
    var checks = 0;
    await ProjectHandoverTests.RunAsync((ok, label) => { if (!ok) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); });
    Console.WriteLine($"All {checks} project handover checks passed.");
    return;
}

if (args.FirstOrDefault() == "--project-documents")
{
    var checks = 0;
    await NextcloudProjectDocumentsTests.RunAsync((ok, label) => { if (!ok) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); });
    Console.WriteLine($"All {checks} project document checks passed.");
    return;
}

if (args.FirstOrDefault() == "--zoho-recurring")
{
    var checks = 0;
    await ZohoRecurringInvoiceTests.RunAsync((ok, label) => { if (!ok) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); });
    Console.WriteLine($"All {checks} Zoho recurring invoice checks passed.");
    return;
}

if (args.FirstOrDefault() == "--zoho-invoices")
{
    var checks = 0;
    await ZohoBooksInvoiceTests.RunAsync((ok, label) => { if (!ok) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); });
    Console.WriteLine($"All {checks} Zoho invoice checks passed.");
    return;
}

if (args.FirstOrDefault() == "--proposal-signing")
{
    var checks = 0;
    await SolutionProposalSigningTests.RunAsync((ok, label) => { if (!ok) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); });
    Console.WriteLine($"All {checks} proposal signing checks passed.");
    return;
}

if (args.FirstOrDefault() == "--project-workspace")
{
    var checks = 0;
    await ProjectWorkspaceTests.RunAsync((ok, label) => { if (!ok) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); });
    Console.WriteLine($"All {checks} project workspace checks passed.");
    return;
}

if (args.FirstOrDefault() == "--collection")
{
    var checks = 0;
    await EquipmentCollectionTests.RunAsync((ok, label) => { if (!ok) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); });
    Console.WriteLine($"All {checks} collection checks passed.");
    return;
}

if (args.FirstOrDefault() == "--evidence-deletion")
{
    var checks = 0;
    await EvidenceDeletionTests.RunAsync((ok, label) => { if (!ok) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); });
    Console.WriteLine($"All {checks} evidence deletion checks passed.");
    return;
}

if (args.FirstOrDefault() == "--support-integration")
{
    var checks = 0;
    await SupportIntegrationTests.RunAsync((ok, label) => { if (!ok) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); });
    Console.WriteLine($"All {checks} Support integration checks passed.");
    return;
}

if (args.FirstOrDefault() == "--levantamiento-integration")
{
    var checks = 0;
    await LevantamientoIntegrationTests.RunAsync((ok, label) => { if (!ok) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); });
    Console.WriteLine($"All {checks} Levantamiento integration checks passed.");
    return;
}

if (args.FirstOrDefault() == "--payroll-postgres")
{
    var checks = 0;
    await PayrollPostgresTests.RunAsync((ok, label) => { if (!ok) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); });
    Console.WriteLine($"All {checks} PostgreSQL payroll checks passed.");
    return;
}

if (args.FirstOrDefault() == "--operations")
{
    var checks = 0;
    await OperationsFlowTests.RunAsync((ok, label) => { if (!ok) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); });
    Console.WriteLine($"All {checks} operations checks passed.");
    return;
}

var root = Path.GetFullPath(args.FirstOrDefault() is "--annex" or "--web-contract" or "--contacts" ? "HNControl.Web" : args.FirstOrDefault() ?? "HNControl.Web");
var service = new TemplateDocxService(new TestEnvironment(root));
var client = new Client { Name = "Cliente de prueba", LegalRepresentative = "Representante de prueba" };
var doc = new ClientLegalDocument
{
    DocumentType = ClientLegalDocumentType.Contract,
    TermsBody = """__TPLJSON__{"CONTRATOC":"Nombre anterior","PERIODOC":"12 meses"}"""
};
var count = 0;
var ns = XNamespace.Get("http://schemas.openxmlformats.org/wordprocessingml/2006/main");
XDocument Read(byte[] bytes)
{
    using var zip = new ZipArchive(new MemoryStream(bytes));
    using var stream = zip.GetEntry("word/document.xml")!.Open();
    return XDocument.Load(stream);
}
string Cell(XDocument xml, string label) =>
    string.Concat(xml.Descendants(ns + "tr")
        .First(r => string.Concat(r.Descendants(ns + "t").Select(t => t.Value)).StartsWith(label))
        .Elements(ns + "tc").Last().Descendants(ns + "t").Select(t => t.Value)).Trim();
void Check(bool condition, string description)
{
    if (!condition) throw new Exception("FAIL: " + description);
    count++;
    Console.WriteLine("PASS: " + description);
}
if (args.FirstOrDefault() == "--web-contract")
{
    await WebServiceContractMetadataTests.RunAsync(Check);
    await WebContractTests.RunAsync(service, Check);
    Console.WriteLine($"All {count} web contract checks passed.");
    return;
}
if (args.FirstOrDefault() == "--contacts")
{
    await ClientContactRoutingTests.RunAsync(service, Check);
    Console.WriteLine($"All {count} contact routing checks passed.");
    return;
}
if (args.FirstOrDefault() == "--annex")
{
    ClientServiceAnnexTests.Run(Check);
    await AnnexContractTests.RunAsync(service, Check);
    SimplifiedAnnexTests.Run(service, Check);
    Console.WriteLine($"All {count} annex checks passed.");
    return;
}
ClientServiceContract Contract(string label, string notes, ClientServiceType type = ClientServiceType.Internet) =>
    new() { Label = label, Notes = notes + "\n[META] Plazo=24", ServiceType = type };
var cases = new[]
{
    (Contract("Internet Dedicado", "[META] InternetCapacidad=10"), "Internet Dedicado 10 MB"),
    (Contract("Internet Empresarial", "[META] InternetCapacidad=100"), "Internet Empresarial 100 MB"),
    (Contract("Internet Dedicado", ""), "Internet Dedicado"),
    (Contract("Telefonía", "[META] InternetCapacidad=10", ClientServiceType.Telefonia), "Telefonía"),
    (Contract("Internet Dedicado", "[META] InternetCapacidad=Otro\n[META] InternetCapacidadOtro=2 Gbps"), "Internet Dedicado 2 Gbps"),
    (Contract("Internet Dedicado", "[META] InternetCapacidad=Otro"), "Internet Dedicado"),
    (Contract("Internet Dedicado 10 MB", "[META] InternetCapacidad=10"), "Internet Dedicado 10 MB"),
    (Contract("Internet Dedicado 100 Mbps", "[META] InternetCapacidad=20"), "Internet Dedicado 20 MB"),
    (Contract("Internet y telefonía", "[META] TiposServicio=Telefonia|Internet\n[META] InternetCapacidad=50", ClientServiceType.Telefonia), "Internet y telefonía 50 MB"),
    (Contract("Internet & datos", "[META] InternetCapacidad=Otro\n[META] InternetCapacidadOtro=2 Gbps & respaldo"), "Internet & datos 2 Gbps & respaldo")
};
foreach (var (contract, expected) in cases)
{
    var xml = Read(service.BuildClientLegalDocx(doc, client, contract));
    Check(Cell(xml, "Servicios Contratados:") == expected.Replace(" MB", " Mbps"), expected);
    Check(Cell(xml, "Periodo de Contratación:") == "24 meses", "Plazo nuevo sin pena automática sobre rentas");
}
var noContract = Read(service.BuildClientLegalDocx(doc, client, null));
Check(Cell(noContract, "Servicios Contratados:") == "Nombre anterior", "Documento sin contrato conserva su servicio");
var indefinite = Contract("Internet Dedicado", "[META] InternetCapacidad=10");
indefinite.Notes = "[META] InternetCapacidad=10\n[META] Plazo=Indefinido";
Check(Cell(Read(service.BuildClientLegalDocx(doc, client, indefinite)), "Periodo de Contratación:")
    == "Indefinido", "Plazo indefinido sin penalidad automática");
doc.DocumentType = ClientLegalDocumentType.NDA;
var nda = Read(service.BuildClientLegalDocx(doc, client, cases[0].Item1));
Check(!nda.ToString().Contains("Cancelación Anticipada"), "NDA sin cláusula de cancelación");
doc.DocumentType = ClientLegalDocumentType.Contract;
if (args.Length > 1)
{
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[1]))!);
    File.WriteAllBytes(args[1], service.BuildClientLegalDocx(doc, client, cases[0].Item1));
}
await ClientCommunicationTests.RunAsync(service, Check);
await ClientContactRoutingTests.RunAsync(service, Check);
await DeliveryCommunicationTests.RunAsync(service, Check);
await WelcomeContractSelectionTests.RunAsync(Check);
await SystemHealthTests.RunAsync(root, Check);
await ModuleSuspensionTests.RunAsync(Check);
await CarrierDeletionTests.RunAsync(Check);
await EngineeringNotificationSettingsTests.RunAsync(Check);
await ServiceOrderCreationNotificationTests.RunAsync(Check);
await ServiceOrderCreationPathsTests.RunAsync(Check);
await SupportIntegrationTests.RunAsync(Check);
await WhatsAppTests.RunAsync(Check);
await CheckInIntegrationTests.RunAsync(Check);
await SupportTicketLinksTests.RunAsync(Check);
await InternalDocumentsTests.RunAsync(Check);
await SgsiRegistryTests.RunAsync(Check);
await SgsiOperationsTests.RunAsync(Check);
await SgsiFoundationTests.RunAsync(Check);
await EmployeeRecordStorageTests.RunAsync(Check);
await EmployeeRecordWorkflowTests.RunAsync(Check);
await EmployeeRecordPhotoTests.RunAsync(Check);
await EmployeeRecordPageTests.RunAsync(Check);
await LevantamientoIntegrationTests.RunAsync(Check);
SignatureLayoutTests.Run(service, Check);
EventContractTests.Run(service, Check);
await RelatedFormDataTests.RunAsync(Check);
await ProjectWorkspaceTests.RunAsync(Check);
await ProjectHandoverTests.RunAsync(Check);
await ProjectReminderTests.RunAsync(Check);
await NextcloudProjectDocumentsTests.RunAsync(Check);
await ZohoBooksInvoiceTests.RunAsync(Check);
await ZohoInvoiceDispatchTests.RunAsync(Check);
await ZohoContactSyncTests.RunAsync(Check);
await ZohoRecurringInvoiceTests.RunAsync(Check);
await SolutionProposalSigningTests.RunAsync(Check);
await ServiceOrderEditBindingTests.RunAsync(Check);
await ServiceOrderReportTests.RunAsync(root, Check);
await ServiceOrderReportEmailTests.RunAsync(Check);
await EvidenceDeletionTests.RunAsync(Check);
await EquipmentCollectionTests.RunAsync(Check);
await OrderDeliveryTests.RunAsync(Check);
await OperationsFlowTests.RunAsync(Check);
await PerformanceFlowTests.RunAsync(Check);
await ActiveEmployeeVisibilityTests.RunAsync(Check);
await ContractRenewalTests.RunAsync(Check);
ContractRenewalTests.CheckTemplate(root, service, Check);
ServiceSlaTests.Run(service, Check);
ClientServiceAnnexTests.Run(Check);
await AnnexContractTests.RunAsync(service, Check);
SimplifiedAnnexTests.Run(service, Check);
await WebServiceContractMetadataTests.RunAsync(Check);
await WebContractTests.RunAsync(service, Check);
EventDeliveryDesignTests.Run(service, Check);
await UnsignedDocumentDeletionTests.RunAsync(service, Check);
await ServiceInventoryTests.RunAsync(Check);
ContractAutographTests.Run(service, Check);
Console.WriteLine($"All {count} checks passed.");

sealed class TestEnvironment(string root) : IWebHostEnvironment
{
    public string ContentRootPath { get; set; } = root;
    public string WebRootPath { get; set; } = root;
    public string EnvironmentName { get; set; } = "Testing";
    public string ApplicationName { get; set; } = "ContractTests";
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
}

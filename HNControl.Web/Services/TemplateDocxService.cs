using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using HNControl.Web.Models;

namespace HNControl.Web.Services;

public class TemplateDocxService : ITemplateDocxService
{
    private readonly IWebHostEnvironment _env;

    public TemplateDocxService(IWebHostEnvironment env)
    {
        _env = env;
    }

    public byte[] BuildClientLegalDocx(ClientLegalDocument document, Client client, ClientServiceContract? contract)
    {
        var newDraft = document.Status == ClientLegalDocumentStatus.Draft &&
            !document.SignedAt.HasValue && !document.ProviderSignedAt.HasValue && string.IsNullOrEmpty(document.PdfStoragePath);
        var revision = newDraft ? ClientSigningSnapshot.CurrentServiceTemplateRevision : 0;
        var eventRevision = newDraft ? ClientSigningSnapshot.CurrentEventTemplateRevision : 1;
        var webRevision = newDraft ? WebServiceContract.TemplateRevision(contract) : 0;
        ContractProviderIdentity? providerIdentity = null;
        if (!string.IsNullOrWhiteSpace(document.SigningSnapshotJson))
        {
            var snapshot = JsonSerializer.Deserialize<ClientSigningSnapshot>(document.SigningSnapshotJson)
                ?? throw new InvalidOperationException("No se pudo leer la versión del contrato preparada para firma.");
            client = snapshot.Client;
            contract = snapshot.Contract;
            providerIdentity = snapshot.ProviderIdentity;
            revision = snapshot.ServiceTemplateRevision ?? (snapshot.UsesCorporateServiceTemplate ? 1 : 0);
            eventRevision = snapshot.EventTemplateRevision ?? 1;
            webRevision = snapshot.WebTemplateRevision ?? 0;
        }
        var templateName = document.DocumentType == ClientLegalDocumentType.NDA
            ? "NDA.docx"
            : webRevision > 0 ? webRevision switch
            {
                1 => "Contrato_Servicios_Web_v1.docx",
                2 => "Contrato_Servicios_Web_Checkin_v2.docx",
                _ => throw new InvalidOperationException("La revisión de la plantilla de servicios web no está disponible.")
            }
            : EventContract.IsEvent(contract) ? eventRevision switch
            {
                1 => "Contrato_Eventual.docx",
                2 => "Contrato_Eventual_v2.docx",
                _ => throw new InvalidOperationException("La revisión de la plantilla eventual no está disponible.")
            }
            : revision switch
            {
                0 => "Contrato_Blanco.docx",
                1 => "Contrato_Servicios.docx",
                2 => "Contrato_Servicios_v2.docx",
                3 => "Contrato_Servicios_v3.docx",
                4 => "Contrato_Servicios_v4.docx",
                5 => "Contrato_Servicios_v5.docx",
                _ => throw new InvalidOperationException("La revisión de la plantilla del contrato no está disponible.")
            };

        var bytes = LoadTemplateBytes(templateName);
        var replacements = document.DocumentType == ClientLegalDocumentType.NDA
            ? BuildNdaReplacements(document, client)
            : BuildContractReplacements(document, client, contract);
        if (document.DocumentType == ClientLegalDocumentType.Contract &&
            (EventContract.IsEvent(contract) ? eventRevision >= 2 : revision > 0))
            replacements["FECHAHOY"] = AppTime.ToMx(document.CreatedAt).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        if (document.DocumentType == ClientLegalDocumentType.Contract
            && (EventContract.IsEvent(contract) ? eventRevision >= 2 : revision >= 3)
            && replacements["ESTADOC"] == "MÃ©xico")
            replacements["ESTADOC"] = "México";

        if (document.DocumentType == ClientLegalDocumentType.Contract && (webRevision > 0 || !EventContract.IsEvent(contract) && revision >= 4))
        {
            foreach (var field in ClientServiceAnnex.Replacements(contract)) replacements[field.Key] = field.Value;
            replacements["HNNOMBRELEGAL"] = Safe(providerIdentity?.LegalName, "Razón social HN pendiente de configurar");
            replacements["HNRFC"] = Safe(providerIdentity?.Rfc, "No registrado");
            replacements["HNDOMICILIO"] = Safe(providerIdentity?.FiscalAddress, "No registrado");
            replacements["HNCP"] = Safe(providerIdentity?.PostalCode, "No registrado");
            replacements["HNREPRESENTANTE"] = document.ProviderSignedAt.HasValue
                ? Safe(document.ProviderSignedByName, "Representante autorizado de HN") : "Representante autorizado de HN";
            replacements["ANEXOESTADO"] = (revision == 4
                ? ClientServiceAnnex.MissingRequiredV4(contract) : ClientServiceAnnex.MissingRequired(contract)).Count == 0
                ? "Ficha técnica del servicio. Los datos regulatorios deben corresponder a documentos vigentes verificables."
                : "BORRADOR: faltan datos técnicos. Complete el anexo antes de emitirlo para firma.";
            ClientServiceContractMetadata.ParseMeta(contract?.Notes).TryGetValue("Plazo", out var annexTerm);
            var hasExplicitTerm = annexTerm?.Equals("Indefinido", StringComparison.OrdinalIgnoreCase) == true
                || (int.TryParse(annexTerm, out var annexMonths) && annexMonths > 0);
            replacements["PERIODOC"] = hasExplicitTerm ? BuildContractPeriod(document, contract)
                : contract?.ContractStartDate.HasValue == true && contract.ContractEndDate.HasValue
                    ? $"Del {contract.ContractStartDate:dd/MM/yyyy} al {contract.ContractEndDate:dd/MM/yyyy}"
                    : "Sin plazo mínimo registrado";
            replacements["ANEXOVIGENCIA"] = contract?.ContractStartDate.HasValue == true && contract.ContractEndDate.HasValue
                ? $"{contract.ContractStartDate:dd/MM/yyyy} al {contract.ContractEndDate:dd/MM/yyyy}"
                : contract?.ContractStartDate.HasValue == true
                    ? $"Desde {contract.ContractStartDate:dd/MM/yyyy}" : "Inicio por acordar expresamente";
            replacements["CONTRATOC"] = Regex.Replace(replacements["CONTRATOC"], @"\b(\d+(?:[.,]\d+)?)\s+MB\b", "$1 Mbps");
            if (revision >= 5)
                replacements["ANEXOSERVICIO"] = Regex.Replace(Safe(contract?.Label, "Servicio contratado"),
                        @"\b(\d+(?:[.,]\d+)?)\s+MB\b", "$1 Mbps")
                    + (string.IsNullOrWhiteSpace(contract?.Branch) ? "" : " · " + contract.Branch.Trim());
            replacements["RFCC"] = Safe(client.Rfc, "No registrado");
            replacements["CPC"] = Safe(client.FiscalZipCode, "No registrado");
            replacements["EMAILC"] = Safe(client.BillingEmail, client.Email, "No registrado");
            replacements["ESTADOC"] = Safe(client.State, "No registrado");
            replacements["SUCURSALC"] = Safe(contract?.BranchAddress, contract?.Branch, "No registrada");
        }
        if (document.DocumentType == ClientLegalDocumentType.Contract && webRevision > 0)
        {
            foreach (var field in WebServiceContract.Replacements(contract)) replacements[field.Key] = field.Value;
            replacements["CONTRATOC"] = Safe(contract?.Label, "Servicios web mensuales");
            replacements["PERIODOC"] = "Mensual, sin plazo forzoso";
            replacements["ANEXOVIGENCIA"] = contract?.ContractStartDate is { } start
                ? $"A partir del {start:dd/MM/yyyy}" : "Inicio por acordar";
            var monthlyBase = contract?.MonthlyAmount ?? 0m;
            var setupBase = ClientServiceContractMetadata.ParseTechnical(contract?.Notes).InstallationCost;
            string WithVat(decimal value) => (value + decimal.Round(value * 0.16m, 2, MidpointRounding.AwayFromZero))
                .ToString("N2", new CultureInfo("es-MX"));
            replacements["WEBMENSUALTOTAL"] = WithVat(monthlyBase);
            replacements["WEBALTATOTAL"] = WithVat(setupBase);
        }
        return ReplaceDocumentXml(DocxSignatureImages.Insert(bytes, document.ClientSignatureImage, document.ProviderSignatureImage), replacements,
            document.DocumentType == ClientLegalDocumentType.Contract && webRevision > 0
                ? xml => RemoveUnusedWebRows(xml, contract)
                : document.DocumentType == ClientLegalDocumentType.Contract && !EventContract.IsEvent(contract) && revision >= 5
                ? xml => RemoveUnusedServiceAnnexRows(xml, contract) : null);
    }

    private static string RemoveUnusedWebRows(string xml, ClientServiceContract? contract)
    {
        var data = WebServiceContract.Read(contract?.Notes);
        var absent = new List<string>();
        if (string.IsNullOrWhiteSpace(data.PlanName)) absent.Add("WEBPLAN");
        if (!data.LicensedQuantity.HasValue || string.IsNullOrWhiteSpace(data.LicenseUnit)) absent.Add("WEBLICENCIAS");
        var document = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        foreach (var row in document.Descendants(w + "tr").ToList())
            if (absent.Any(token => string.Concat(row.Descendants(w + "t").Select(x => x.Value)).Contains(token, StringComparison.Ordinal)))
                row.Remove();
        return document.ToString(SaveOptions.DisableFormatting);
    }

    private static string RemoveUnusedServiceAnnexRows(string xml, ClientServiceContract? contract)
    {
        var data = ClientServiceAnnex.Read(contract?.Notes);
        var technical = ClientServiceContractMetadata.ParseTechnical(contract?.Notes);
        var internet = contract?.ServiceType == ClientServiceType.Internet
            || technical.ServiceTypes.Contains("Internet", StringComparer.OrdinalIgnoreCase);
        var absent = new List<string>();
        if (!internet) absent.AddRange(["ANEXOMODALIDAD", "ANEXOBAJADA", "ANEXOSUBIDA"]);
        if (string.IsNullOrWhiteSpace(data.UploadCapacity) || string.IsNullOrWhiteSpace(data.Symmetry))
            absent.Add("ANEXOSUBIDA");
        if (!data.InstallationDate.HasValue) absent.Add("ANEXOINSTALACION");
        if (string.IsNullOrWhiteSpace(data.AuthorizationReference) || string.IsNullOrWhiteSpace(data.AuthorizationHolder))
            absent.Add("ANEXOTITULO");
        if (string.IsNullOrWhiteSpace(data.ProfecoRegistration)) absent.Add("ANEXOPROFECO");
        var document = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        foreach (var row in document.Descendants(w + "tr").ToList())
        {
            var text = string.Concat(row.Descendants(w + "t").Select(x => x.Value));
            if (absent.Any(token => text.Contains(token, StringComparison.Ordinal))) row.Remove();
        }
        return document.ToString(SaveOptions.DisableFormatting);
    }

    public byte[] BuildDeliveryDocx(ProjectDeliveryFormat delivery, Client client, Project? project)
    {
        var revision = string.IsNullOrEmpty(delivery.PdfStoragePath) && !delivery.SignedAt.HasValue && !delivery.ProviderSignedAt.HasValue
            ? DeliverySigningSnapshot.CurrentTemplateRevision : 1;
        if (!string.IsNullOrWhiteSpace(delivery.SigningSnapshotJson))
        {
            var snapshot = JsonSerializer.Deserialize<DeliverySigningSnapshot>(delivery.SigningSnapshotJson)
                ?? throw new InvalidOperationException("No se pudo leer la versión del acta preparada para firma.");
            client = snapshot.Client;
            project = snapshot.ProjectTitle == null ? null : new Project { Title = snapshot.ProjectTitle };
            revision = snapshot.TemplateRevision ?? 1;
        }
        var bytes = LoadTemplateBytes(revision switch
        {
            1 => "Acta_Entrega_Material_Servicios.docx",
            2 => "Acta_Entrega_Material_Servicios_v2.docx",
            _ => throw new InvalidOperationException("La revisión de la plantilla del acta no está disponible.")
        });
        var replacements = BuildDeliveryReplacements(delivery, client, project);
        return ReplaceDocumentXml(bytes, replacements, revision >= 2
            ? xml => RemoveUnusedDeliveryRows(xml, delivery.ServiceSummary, delivery.EquipmentSummary)
            : null);
    }

    private static string RemoveUnusedDeliveryRows(string xml, string? serviceSummary, string? equipmentSummary)
    {
        var data = ParseDeliveryTemplateData(serviceSummary, equipmentSummary);
        var document = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        bool HasService(int index) => index < data.Services.Count &&
            new[] { data.Services[index].Servicio, data.Services[index].Modalidad, data.Services[index].Plazo }.Any(x => !string.IsNullOrWhiteSpace(x));
        bool HasEquipment(int index) => index < data.Equipment.Count &&
            new[] { data.Equipment[index].Equipo, data.Equipment[index].Cantidad }.Any(x => !string.IsNullOrWhiteSpace(x));
        foreach (var row in document.Descendants(w + "tr").ToList())
        {
            var text = string.Concat(row.Descendants(w + "t").Select(x => x.Value));
            var service = Regex.Match(text, @"SERVICIO(\d{2})");
            var equipment = Regex.Match(text, @"EQUIPO(\d{2})");
            if (service.Success)
            {
                var index = int.Parse(service.Groups[1].Value, CultureInfo.InvariantCulture) - 1;
                if (!HasService(index) && (index != 0 || Enumerable.Range(0, 5).Any(HasService))) row.Remove();
            }
            else if (equipment.Success)
            {
                var index = int.Parse(equipment.Groups[1].Value, CultureInfo.InvariantCulture) - 1;
                if (!HasEquipment(index) && (index != 0 || Enumerable.Range(0, 5).Any(HasEquipment))) row.Remove();
            }
        }
        return document.ToString(SaveOptions.DisableFormatting);
    }

    private byte[] LoadTemplateBytes(string fileName)
    {
        var path = Path.Combine(_env.ContentRootPath, "assets", "legal-templates", fileName);
        if (!File.Exists(path))
            throw new FileNotFoundException($"No se encontrÃ³ la plantilla {fileName} en assets/legal-templates.");
        return File.ReadAllBytes(path);
    }

    private static byte[] ReplaceDocumentXml(byte[] docxBytes, IReadOnlyDictionary<string, string> replacements, Func<string, string>? prepareXml = null)
    {
        using var input = new MemoryStream(docxBytes);
        using var output = new MemoryStream();

        using (var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true))
        using (var outArchive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in archive.Entries)
            {
                var outEntry = outArchive.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                using var inStream = entry.Open();
                using var outStream = outEntry.Open();

                if (string.Equals(entry.FullName, "word/document.xml", StringComparison.OrdinalIgnoreCase))
                {
                    using var sr = new StreamReader(inStream, Encoding.UTF8, true);
                    var xml = sr.ReadToEnd();
                    if (prepareXml != null) xml = prepareXml(xml);
                    foreach (var kv in replacements)
                    {
                        if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                        var value = System.Security.SecurityElement.Escape(kv.Value) ?? string.Empty;
                        xml = xml.Replace(kv.Key, value, StringComparison.Ordinal);
                        xml = ReplaceSplitPlaceholder(xml, kv.Key, value);
                    }
                    using var sw = new StreamWriter(outStream, new UTF8Encoding(false));
                    sw.Write(xml);
                }
                else
                {
                    inStream.CopyTo(outStream);
                }
            }
        }

        return output.ToArray();
    }

    private static string ReplaceSplitPlaceholder(string xml, string key, string value)
    {
        if (string.IsNullOrWhiteSpace(xml) || string.IsNullOrWhiteSpace(key))
            return xml;

        var separators = @"(?:</w:t>(?:(?!<w:t).)*<w:t[^>]*>|<[^>]+>)*";
        var pattern = string.Join(separators, key.Select(c => Regex.Escape(c.ToString())));
        return Regex.Replace(xml, pattern, _ => value ?? string.Empty, RegexOptions.Singleline);
    }

    private static Dictionary<string, string> BuildNdaReplacements(ClientLegalDocument doc, Client client)
    {
        var cityDate = DateTime.Now.ToString("dd 'de' MMMM yyyy", new CultureInfo("es-MX"));
        var tpl = ParseContractTemplateData(doc.TermsBody);
        var legalName = Safe(tpl.RSCLIENTE, client.Name);
        var legalAddress = Safe(tpl.DIRECCIONC, client.FiscalAddress, client.Address, "Domicilio por confirmar");
        var signer = Safe(tpl.RLCLIENTE, client.LegalRepresentative, client.ContactName, "Representante legal");
        var periodo = Safe(BuildContractPeriod(doc, doc.ClientServiceContract), tpl.PERIODOC, "12 meses");
        var installationCost = FormatMoney(ExtractInstallationCostFromNotes(doc.ClientServiceContract?.Notes));
        var firma = BuildDigitalSignatureText(doc, signer);
        var firmaHash = BuildDigitalSignatureHash(doc, signer);
        var firmaFecha = BuildDigitalSignatureDate(doc);
        var firmaCorreo = BuildDigitalSignatureEmail(doc);

        var replacements = new Dictionary<string, string>
        {
            ["RSCLIENTE"] = legalName,
            ["RLCLIENTE"] = signer,
            ["RFCC"] = Safe(client.Rfc, "XAXX010101000"),
            ["FECHAHOY"] = cityDate,
            ["DIRECCIONC"] = legalAddress,
            ["ESTADOC"] = Safe(tpl.ESTADOC, client.State, "MÃ©xico"),
            ["CPC"] = Safe(client.FiscalZipCode, "00000"),
            ["EMAILC"] = Safe(client.BillingEmail, client.Email, "-"),
            ["CONTRATOC"] = Safe(tpl.CONTRATOC, doc.Title, "NDA"),
            ["PERIODOC"] = periodo,
            ["SUCURSALC"] = Safe(tpl.SUCURSALC, doc.ClientServiceContract?.Branch, "-"),
            ["COSTOCLIENTE"] = Safe((doc.ClientServiceContract?.MonthlyAmount ?? doc.MonthlyAmount ?? 0m).ToString("N2", new CultureInfo("es-MX")), tpl.COSTOCLIENTE),
            ["COSTOINST"] = Safe(installationCost, tpl.COSTOINST),
            ["FIRMACLIENTE"] = firma,
            ["HASHFIRMA"] = firmaHash,
            ["FIRMAHASH"] = firmaHash,
            ["SELLODIGITAL"] = firmaHash,
            ["FIRMAHN"] = BuildProviderSignatureText(doc),
            ["FIRMAFECHA"] = firmaFecha,
            ["FIRMACORREO"] = firmaCorreo,
            ["FIRMAINFO"] = firma,
            ["NOMBREPROYECTO"] = Safe(tpl.NOMBREPROYECTO, doc.ClientServiceContract?.Label, doc.Title, "-"),
            ["NOMBRETECNICO"] = Safe(tpl.NOMBRETECNICO, "-")
        };
        AddSignatureFields(replacements, "SIGNCLIENT", doc.SignedByName, doc.SignedByEmail,
            doc.SignedAt, firmaHash);
        AddSignatureFields(replacements, "SIGNHN", doc.ProviderSignedByName, doc.ProviderSignedByEmail,
            doc.ProviderSignedAt, BuildProviderSignatureHash(doc));
        return replacements;
    }

    private static Dictionary<string, string> BuildContractReplacements(ClientLegalDocument doc, Client client, ClientServiceContract? contract)
    {
        var tpl = ParseContractTemplateData(doc.TermsBody);
        var nowText = DateTime.Now.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        var period = BuildContractPeriod(doc, contract);
        var serviceName = ClientServiceContractMetadata.ServiceName(contract, tpl.CONTRATOC);
        var monthly = Safe((contract?.MonthlyAmount ?? doc.MonthlyAmount ?? 0m).ToString("N2", new CultureInfo("es-MX")), tpl.COSTOCLIENTE);
        var installationCost = Safe(FormatMoney(ExtractInstallationCostFromNotes(contract?.Notes)), tpl.COSTOINST);
        var firma = BuildDigitalSignatureText(doc, Safe(client.LegalRepresentative, client.ContactName));
        var firmaHash = BuildDigitalSignatureHash(doc, Safe(client.LegalRepresentative, client.ContactName));
        var firmaFecha = BuildDigitalSignatureDate(doc);
        var firmaCorreo = BuildDigitalSignatureEmail(doc);

        var replacements = new Dictionary<string, string>
        {
            ["RSCLIENTE"] = Safe(tpl.RSCLIENTE, client.Name),
            ["RLCLIENTE"] = Safe(tpl.RLCLIENTE, client.LegalRepresentative, client.ContactName, "-"),
            ["RFCC"] = Safe(client.Rfc, "XAXX010101000"),
            ["FECHAHOY"] = nowText,
            ["DIRECCIONC"] = Safe(tpl.DIRECCIONC, client.FiscalAddress, client.Address, "Por definir"),
            ["ESTADOC"] = Safe(tpl.ESTADOC, client.State, "MÃ©xico"),
            ["CPC"] = Safe(client.FiscalZipCode, "00000"),
            ["EMAILC"] = Safe(client.BillingEmail, client.Email, "por-confirmar@cliente.com"),
            ["CONTRATOC"] = serviceName,
            ["PERIODOC"] = EventContract.IsEvent(contract) ? period : $"{Safe(period, tpl.PERIODOC, "12 meses")} (Cancelación Anticipada: 30% de rentas devengadas.)",
            ["SUCURSALC"] = Safe(tpl.SUCURSALC, contract?.Branch, contract?.Label, "-"),
            ["COSTOCLIENTE"] = monthly,
            ["COSTOINST"] = installationCost,
            ["FIRMACLIENTE"] = firma,
            ["HASHFIRMA"] = firmaHash,
            ["FIRMAHASH"] = firmaHash,
            ["SELLODIGITAL"] = firmaHash,
            ["FIRMAHN"] = BuildProviderSignatureText(doc),
            ["FIRMAFECHA"] = firmaFecha,
            ["FIRMACORREO"] = firmaCorreo,
            ["FIRMAINFO"] = firma,
            ["NOMBREPROYECTO"] = Safe(tpl.NOMBREPROYECTO, contract?.Label, doc.Title, "-"),
            ["NOMBRETECNICO"] = Safe(tpl.NOMBRETECNICO, "-"),
            ["EVENTOSITIO"] = Safe(contract?.BranchAddress, contract?.Branch, "-"),
            ["EVENTONUMERO"] = Safe(contract?.ContractNumber, "-"),
            ["EVENTOALCANCE"] = ClientServiceContractMetadata.StripMeta(contract?.Notes)
        };
        AddSignatureFields(replacements, "SIGNCLIENT", doc.SignedByName, doc.SignedByEmail, doc.SignedAt, firmaHash);
        AddSignatureFields(replacements, "SIGNHN", doc.ProviderSignedByName, doc.ProviderSignedByEmail, doc.ProviderSignedAt, BuildProviderSignatureHash(doc));
        return replacements;
    }

    private static Dictionary<string, string> BuildDeliveryReplacements(ProjectDeliveryFormat delivery, Client client, Project? project)
    {
        var tpl = ParseDeliveryTemplateData(delivery.ServiceSummary, delivery.EquipmentSummary);
        var dt = delivery.DeliveryDate.ToString("dd 'de' MMMM yyyy", new CultureInfo("es-MX"));
        var shortDate = delivery.DeliveryDate.ToString("dd/MM/yyyy", new CultureInfo("es-MX"));
        var r = new Dictionary<string, string>
        {
            // Replace legacy literal names before inserting client values. Otherwise a real
            // representative named like the old sample could be replaced with the provider.
            ["Naturasol S.A. de C.V."] = Safe(client.Name),
            ["Sistema BioTime PRO"] = Safe(project?.Title, tpl.NOMBREPROYECTO, "Servicio contratado"),
            ["Jorge Alberto Santana Torres"] = Safe(delivery.ProviderSignedByName, tpl.NOMBRETECNICO, "Responsable HN"),
            ["RamsÃ©s Estrada Gaona"] = Safe(delivery.ReceiverName, "Recibe cliente"),
            ["Ramses Estrada Gaona"] = Safe(delivery.ReceiverName, "Recibe cliente"),
            ["Oficinas Corporativas"] = Safe(delivery.DeliveryLocation),
            ["15 de julio 2025"] = shortDate,

            ["RSCLIENTE"] = Safe(client.Name),
            ["RLCLIENTE"] = Safe(client.LegalRepresentative, "-"),
            ["CORREOFACTURA"] = Safe(client.BillingEmail, "-"),
            ["FECHAHOY"] = dt,
            ["ACTAFOLIO"] = $"ACT-{delivery.Id.ToString("N")[..8].ToUpperInvariant()}",
            ["LUGARENTREGA"] = Safe(delivery.DeliveryLocation, "-"),
            ["RECEPTORACTA"] = Safe(delivery.ReceiverName, client.LegalRepresentative, client.ContactName, "-"),
            ["DIRECCIONC"] = Safe(client.FiscalAddress, client.Address, delivery.DeliveryLocation, "-"),
            ["NOMBREPROYECTO"] = Safe(project?.Title, tpl.NOMBREPROYECTO, delivery.Title, "-"),
            ["NOMBRETECNICO"] = Safe(tpl.NOMBRETECNICO, delivery.ProviderSignedByName, "Técnico asignado"),
            ["SEGMENTOLAN"] = Safe(tpl.SEGMENTOLAN, ""),
            ["IPPUBLICA"] = Safe(tpl.IPPUBLICA, ""),
            ["FIRMACLIENTE"] = DeliverySignature(delivery.SignedByName, delivery.SignedByEmail, delivery.SignedAt, BuildDeliverySignatureHash(delivery, false)),
            ["FIRMAHN"] = DeliverySignature(delivery.ProviderSignedByName, delivery.ProviderSignedByEmail, delivery.ProviderSignedAt, BuildDeliverySignatureHash(delivery, true))
        };

        for (var i = 1; i <= 5; i++)
        {
            var idx = i - 1;
            var s = idx < tpl.Services.Count ? tpl.Services[idx] : new DeliveryServiceRow();
            var h = idx < tpl.Equipment.Count ? tpl.Equipment[idx] : new DeliveryEquipmentRow();
            r[$"SERVICIO{i:00}"] = Safe(s.Servicio, "");
            r[$"SMODAL{i:00}"] = Safe(s.Modalidad, "");
            r[$"SPLAZO{i:00}"] = Safe(s.Plazo, "");
            r[$"SATISFACCION{i:00}"] = new[] { s.Servicio, s.Modalidad, s.Plazo }.Any(x => !string.IsNullOrWhiteSpace(x)) ? "Sí" : "-";
            r[$"EQUIPO{i:00}"] = Safe(h.Equipo, "");
            r[$"ECANTIDAD{i:00}"] = Safe(h.Cantidad, "");
        }

        AddSignatureFields(r, "SIGNCLIENT", delivery.SignedByName, delivery.SignedByEmail,
            delivery.SignedAt, BuildDeliverySignatureHash(delivery, false));
        AddSignatureFields(r, "SIGNHN", delivery.ProviderSignedByName, delivery.ProviderSignedByEmail,
            delivery.ProviderSignedAt, BuildDeliverySignatureHash(delivery, true));
        return r;
    }

    private static string DeliverySignature(string? name, string? email, DateTime? signedAt, string hash) => signedAt.HasValue
        ? $"Firmado digitalmente por {name} ({email}), {signedAt:dd/MM/yyyy HH:mm} UTC. Hash: {hash}"
        : "PENDIENTE DE FIRMA";

    private static void AddSignatureFields(Dictionary<string, string> replacements, string prefix,
        string? name, string? email, DateTime? signedAt, string hash)
    {
        // Separate paragraphs allow Word/LibreOffice to wrap naturally without fixed-height boxes.
        replacements[prefix + "STATUS"] = signedAt.HasValue ? "Firmado digitalmente" : "PENDIENTE DE FIRMA";
        replacements[prefix + "NAME"] = signedAt.HasValue ? Safe(name, "-") : "-";
        replacements[prefix + "EMAIL"] = signedAt.HasValue ? Safe(email, "-") : "-";
        replacements[prefix + "DATE"] = signedAt.HasValue
            ? signedAt.Value.ToUniversalTime().ToString("dd/MM/yyyy HH:mm 'UTC'", CultureInfo.InvariantCulture) : "-";
        replacements[prefix + "HASH"] = signedAt.HasValue ? hash : "-";
    }

    private static string BuildDeliverySignatureHash(ProjectDeliveryFormat delivery, bool provider)
    {
        var signedAt = provider ? delivery.ProviderSignedAt : delivery.SignedAt;
        if (!signedAt.HasValue) return "-";
        var name = provider ? delivery.ProviderSignedByName : delivery.SignedByName;
        var email = provider ? delivery.ProviderSignedByEmail : delivery.SignedByEmail;
        var role = provider ? "HN" : "CLIENTE";
        var payload = $"{delivery.Id}|ACTA|{role}|{name}|{email}|{signedAt.Value.ToUniversalTime():O}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))[..16];
    }

    public static string BuildContractPeriod(ClientLegalDocument doc, ClientServiceContract? contract)
    {
        if (EventContract.IsEvent(contract))
        {
            var error = EventContract.Validate(contract!.ContractStartDate, contract.ContractEndDate, contract.MonthlyAmount);
            if (error != null) throw new InvalidOperationException(error);
            return EventContract.Period(contract);
        }
        var explicitTerm = ExtractContractTermFromNotes(contract?.Notes);
        if (!string.IsNullOrWhiteSpace(explicitTerm))
            return explicitTerm;

        static int? EstimateMonths(DateTime? start, DateTime? end)
        {
            if (!start.HasValue || !end.HasValue)
                return null;

            var s = start.Value.Date;
            var e = end.Value.Date;
            if (e < s)
                (s, e) = (e, s);

            var months = (int)Math.Round((e - s).TotalDays / 30.4375, MidpointRounding.AwayFromZero);
            return Math.Max(1, months);
        }

        var months =
            EstimateMonths(doc.ContractStartDate, doc.ContractEndDate) ??
            EstimateMonths(contract?.ContractStartDate, contract?.ContractEndDate);

        return $"{(months ?? 12)} meses";
    }

    private static string? ExtractContractTermFromNotes(string? notes)
    {
        foreach (var line in (notes ?? string.Empty).Split('\n'))
        {
            var clean = line.Trim().TrimEnd('\r');
            if (!clean.StartsWith("[META]", StringComparison.OrdinalIgnoreCase))
                continue;

            var payload = clean.Substring(6).Trim();
            var parts = payload.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !parts[0].Equals("Plazo", StringComparison.OrdinalIgnoreCase))
                continue;

            var value = parts[1].Trim();
            if (string.IsNullOrWhiteSpace(value))
                continue;

            if (value.Equals("Indefinido", StringComparison.OrdinalIgnoreCase))
                return "Indefinido";

            var digits = new string(value.Where(char.IsDigit).ToArray());
            if (int.TryParse(digits, out var months) && months > 0)
                return $"{months} meses";
        }

        return null;
    }

    private static decimal ExtractInstallationCostFromNotes(string? notes)
    {
        foreach (var line in (notes ?? string.Empty).Split('\n'))
        {
            var clean = line.Trim().TrimEnd('\r');
            if (!clean.StartsWith("[META]", StringComparison.OrdinalIgnoreCase))
                continue;

            var payload = clean.Substring(6).Trim();
            var parts = payload.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2)
                continue;

            var key = parts[0];
            if (!key.Equals("CostoInstalacion", StringComparison.OrdinalIgnoreCase) &&
                !key.Equals("COSTOINST", StringComparison.OrdinalIgnoreCase))
                continue;

            return ParseMoney(parts[1]);
        }

        return 0m;
    }

    private static decimal ParseMoney(string? value)
    {
        var raw = (value ?? string.Empty).Trim();
        if (decimal.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var invariant))
            return Math.Max(0m, invariant);
        if (decimal.TryParse(raw, NumberStyles.Any, new CultureInfo("es-MX"), out var localized))
            return Math.Max(0m, localized);
        return 0m;
    }

    private static string FormatMoney(decimal value) =>
        Math.Max(0m, value).ToString("N2", new CultureInfo("es-MX"));

    private static string Safe(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
                return v.Trim();
        }
        return "-";
    }

    
    private static string BuildDigitalSignatureText(ClientLegalDocument doc, string fallbackName)
    {
        if (!doc.SignedAt.HasValue)
            return "PENDIENTE DE FIRMA";

        var signer = Safe(doc.SignedByName, fallbackName);
        var email = Safe(doc.SignedByEmail, "-");
        var date = doc.SignedAt.Value.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
        var payload = $"{doc.Id}|{signer}|{email}|{doc.SignedAt:O}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))[..16];
        return $"Firmado digitalmente por {signer} ({email}) el {date}. Hash: {hash}";
    }

    private static string BuildDigitalSignatureHash(ClientLegalDocument doc, string fallbackName)
    {
        if (!doc.SignedAt.HasValue)
            return "PENDIENTE DE FIRMA";

        var signer = Safe(doc.SignedByName, fallbackName);
        var email = Safe(doc.SignedByEmail, "-");
        var payload = $"{doc.Id}|{signer}|{email}|{doc.SignedAt:O}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))[..16];
    }

    private static string BuildDigitalSignatureDate(ClientLegalDocument doc)
    {
        if (!doc.SignedAt.HasValue)
            return "PENDIENTE DE FIRMA";

        return doc.SignedAt.Value.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
    }

    private static string BuildDigitalSignatureEmail(ClientLegalDocument doc)
    {
        if (!doc.SignedAt.HasValue)
            return "PENDIENTE DE FIRMA";

        return Safe(doc.SignedByEmail, "-");
    }

    private static string BuildProviderSignatureText(ClientLegalDocument doc)
    {
        if (!doc.ProviderSignedAt.HasValue) return "PENDIENTE DE FIRMA HN SOLUTIONS";
        var hash = BuildProviderSignatureHash(doc);
        return $"Firmado digitalmente por {doc.ProviderSignedByName} ({doc.ProviderSignedByEmail}), en representación de HN Solutions, el {doc.ProviderSignedAt:dd/MM/yyyy HH:mm} UTC. Hash: {hash}";
    }

    private static string BuildProviderSignatureHash(ClientLegalDocument doc)
    {
        if (!doc.ProviderSignedAt.HasValue) return "-";
        var payload = $"{doc.Id}|HN|{doc.ProviderSignedByUserId}|{doc.ProviderSignedByEmail}|{doc.ProviderSignedAt:O}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))[..16];
    }

    private static ContractTemplateData ParseContractTemplateData(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !raw.StartsWith("__TPLJSON__", StringComparison.Ordinal))
            return new ContractTemplateData();

        try
        {
            var json = raw["__TPLJSON__".Length..];
            return JsonSerializer.Deserialize<ContractTemplateData>(json) ?? new ContractTemplateData();
        }
        catch
        {
            return new ContractTemplateData();
        }
    }

    private static DeliveryTemplateData ParseDeliveryTemplateData(string? serviceSummary, string? equipmentSummary)
    {
        if (!string.IsNullOrWhiteSpace(serviceSummary) && serviceSummary.StartsWith("__DELIVERYJSON__", StringComparison.Ordinal))
        {
            try
            {
                var json = serviceSummary["__DELIVERYJSON__".Length..];
                var parsed = JsonSerializer.Deserialize<DeliveryTemplateData>(json);
                if (parsed != null)
                    return parsed;
            }
            catch
            {
            }
        }

        return new DeliveryTemplateData();
    }

    private sealed class ContractTemplateData
    {
        public string? RSCLIENTE { get; set; }
        public string? RLCLIENTE { get; set; }
        public string? DIRECCIONC { get; set; }
        public string? ESTADOC { get; set; }
        public string? CONTRATOC { get; set; }
        public string? PERIODOC { get; set; }
        public string? SUCURSALC { get; set; }
        public string? COSTOCLIENTE { get; set; }
        public string? COSTOINST { get; set; }
        public string? FIRMACLIENTE { get; set; }
        public string? NOMBREPROYECTO { get; set; }
        public string? NOMBRETECNICO { get; set; }
    }

    private sealed class DeliveryTemplateData
    {
        public string? NOMBREPROYECTO { get; set; }
        public string? NOMBRETECNICO { get; set; }
        public string? SEGMENTOLAN { get; set; }
        public string? IPPUBLICA { get; set; }
        public List<DeliveryServiceRow> Services { get; set; } = [];
        public List<DeliveryEquipmentRow> Equipment { get; set; } = [];
    }

    private sealed class DeliveryServiceRow
    {
        public string? Servicio { get; set; }
        public string? Modalidad { get; set; }
        public string? Plazo { get; set; }
    }

    private sealed class DeliveryEquipmentRow
    {
        public string? Equipo { get; set; }
        public string? Cantidad { get; set; }
    }
}

using System.Text;
using System.Text.Json;
using HNControl.Web.Controllers.Integrations;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

internal static class LevantamientoIntegrationTests
{
    public static async Task RunAsync(Action<bool,string> check)
    {
        var key = new string('k',64);
        async Task<(bool invoked,int? status)> Authenticate(string? configured,string? supplied,string header="X-HN-Levantamiento-Key") {
            var cfg=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> { ["LevantamientoIntegration:ApiKey"]=configured,["SupportIntegration:ApiKey"]=key }).Build();
            var http=new DefaultHttpContext();if(supplied!=null)http.Request.Headers[header]=supplied;
            var action=new ActionContext(http,new RouteData(),new ActionDescriptor());
            var context=new ActionExecutingContext(action,new List<IFilterMetadata>(),new Dictionary<string,object?>(),new object());
            var invoked=false;
            await new LevantamientoIntegrationAuth(cfg).OnActionExecutionAsync(context,()=>{invoked=true;return Task.FromResult(new ActionExecutedContext(action,new List<IFilterMetadata>(),new object()));});
            return(invoked,(context.Result as ObjectResult)?.StatusCode);
        }
        check(await Authenticate(null,key)==(false,503) && await Authenticate("corta",key)==(false,503)
            && await Authenticate(key,null)==(false,401) && await Authenticate(key,"incorrecta")==(false,401)
            && (await Authenticate(key,key)).invoked,
            "Levantamiento: filtro exige su propia clave y devuelve 401/503");
        check(await Authenticate(new string('z',64),key,"X-HN-Support-Key")==(false,401),
            "Levantamiento: la clave de Support no abre la consulta de clientes");

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var client = new Client { Name="Empresa Lev",ClientCode="CLI-100",Rfc="ABC010101XY1",Email="admin@lev.test; compras@lev.test",
            BillingEmail="factura@lev.test",Phone="5550001111",ContactName="Ana Pérez",Address="Av. Reforma 1",Municipality="Cuauhtémoc",State="CDMX",
            BusinessLine="Manufactura",FiscalAddress="DOMICILIO FISCAL SECRETO",FiscalZipCode="06000",LegalRepresentative="Rep Legal",
            LegalPosition="Director General",LegalEmail="legal@lev.test",IsActive=true };
        client.Contacts.Add(new ClientContact { Name="Luis Gómez",Email="luis@lev.test",Phone="5552223333",Role="Sistemas" });
        var inactive = new Client { Name="Inactivo",ClientCode="CLI-200",Rfc="INA010101AA1",Email="x@inactivo.test",IsActive=false };
        var lead = new Client { Name="Prospecto",ClientCode="CLI-300",Rfc="PRO010101AA1",Email="x@lead.test",IsActive=true,IsTemporaryLead=true };
        db.Clients.AddRange(client,inactive,lead);
        await db.SaveChangesAsync();

        var surveys = new LevantamientoSurveyService(db);
        var controller = new LevantamientoController(db, surveys);
        JsonElement Json(IActionResult result) => JsonSerializer.SerializeToElement(((ObjectResult)result).Value,new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Task<IActionResult> Lookup(string rfc,string email) => controller.Lookup(new ClientLookupInput { Rfc=rfc,Email=email });

        // ---------- Consulta de cliente ----------
        var soloRfc = Json(await Lookup("abc 010101-xy1",""));
        var empresa = soloRfc.GetProperty("client");
        check(soloRfc.GetProperty("found").GetBoolean() && !soloRfc.GetProperty("contactVerified").GetBoolean()
            && empresa.GetProperty("clientCode").GetString()=="CLI-100" && empresa.GetProperty("name").GetString()=="Empresa Lev"
            && empresa.GetProperty("contactName").GetString()=="Rep Legal" && empresa.GetProperty("contactRole").GetString()=="Director General"
            && empresa.GetProperty("phone").GetString()=="5550001111" && empresa.GetProperty("email").GetString()=="admin@lev.test"
            && empresa.GetProperty("city").GetString()=="Cuauhtémoc, CDMX" && empresa.GetProperty("address").GetString()=="Av. Reforma 1"
            && empresa.GetProperty("businessLine").GetString()=="Manufactura",
            "Levantamiento: solo RFC devuelve representante legal, teléfono y correo principal");
        var text = soloRfc.ToString();
        check(!text.Contains("SECRETO") && !text.Contains("06000") && !text.Contains("legal@lev.test") && !text.Contains("factura@lev.test")
            && !text.Contains("compras@lev.test") && !empresa.TryGetProperty("id",out _),
            "Levantamiento: no exporta datos fiscales, correos de facturación/legales, correos secundarios ni ids internos");
        var byContact = Json(await Lookup("cli-100","luis@lev.test"));
        var contacto = byContact.GetProperty("client");
        check(byContact.GetProperty("contactVerified").GetBoolean() && contacto.GetProperty("contactName").GetString()=="Luis Gómez"
            && contacto.GetProperty("contactRole").GetString()=="Sistemas" && contacto.GetProperty("phone").GetString()=="5552223333"
            && contacto.GetProperty("email").GetString()=="luis@lev.test",
            "Levantamiento: número de cliente + correo de un contacto devuelve ese contacto");
        var compras = Json(await Lookup("ABC010101XY1","COMPRAS@lev.test"));
        check(compras.GetProperty("contactVerified").GetBoolean() && compras.GetProperty("client").GetProperty("email").GetString()=="compras@lev.test"
            && compras.GetProperty("client").GetProperty("contactName").GetString()=="Rep Legal",
            "Levantamiento: correo propio del cliente lo verifica y conserva ese correo");
        check(await Lookup("ABC010101XY1","factura@lev.test") is OkObjectResult,
            "Levantamiento: acepta correo de facturación registrado");
        var otroCorreo = Json(await Lookup("ABC010101XY1","otro@lev.test"));
        check(!otroCorreo.GetProperty("contactVerified").GetBoolean() && otroCorreo.GetProperty("client").GetProperty("email").GetString()=="admin@lev.test",
            "Levantamiento: RFC con correo no registrado responde como búsqueda solo por RFC");
        check(await Lookup("CLI-100","") is BadRequestObjectResult && await Lookup("CLI-100","otro@lev.test") is NotFoundObjectResult,
            "Levantamiento: número de cliente (consecutivo) exige correo registrado");
        check(await Lookup("ZZZ010101XY1","") is NotFoundObjectResult && await Lookup("ZZZ010101XY1","admin@lev.test") is NotFoundObjectResult
            && await Lookup("ABC010101XY1","luis.lev.test") is BadRequestObjectResult && await Lookup("ABC0101","") is BadRequestObjectResult,
            "Levantamiento: RFC inexistente, mal formado o correo inválido no devuelven datos");
        check(await Lookup("INA010101AA1","x@inactivo.test") is NotFoundObjectResult && await Lookup("PRO010101AA1","x@lead.test") is NotFoundObjectResult
            && await Lookup("INA010101AA1","") is NotFoundObjectResult && await Lookup("PRO010101AA1","") is NotFoundObjectResult,
            "Levantamiento: excluye clientes inactivos y prospectos temporales");
        check(await Lookup("ab","admin@lev.test") is BadRequestObjectResult && await Lookup(new string('A',25),"admin@lev.test") is BadRequestObjectResult,
            "Levantamiento: valida longitud del RFC / número de cliente");

        // ---------- Recepción de levantamientos ----------
        var pdf = Convert.ToBase64String(Encoding.ASCII.GetBytes("%PDF-1.4 prueba"));
        var sections = JsonSerializer.SerializeToElement(new object[] {
            new { titulo="Internet dedicado", items=new object[] { new { h="Sitio" }, new { k="Ancho de banda", v="100 Mbps" },
                new { k="Ubicación", v="https://www.google.com/maps?q=19.4,-99.1" } } } });
        LevantamientoSurveyInput Input(string externalId, string company, string? rfc=null, string? code=null, string? sitesName=null, byte[]? sites=null) => new()
        {
            ExternalId=externalId, Company=company, Rfc=rfc, ClientCode=code, ContactName="Marta Ruiz", ContactRole="Compras",
            Email="Marta@Nueva.test", Phone="5559998888", City="Monterrey, Nuevo León", Address="Calle 1", BusinessLine="Logística",
            Services=["Internet dedicado"], Urgency="Este mes", Sections=sections, PdfFileName="lev.pdf", PdfBase64=pdf,
            SitesFileName=sitesName, SitesBase64=sites==null ? null : Convert.ToBase64String(sites)
        };

        var created = await controller.Survey(Input("lev-1","Empresa Lev",rfc:"abc-010101-xy1"), default) as ObjectResult;
        var createdBody = Json(created!);
        var repeated = await controller.Survey(Input("lev-1","Otra razón"), default) as ObjectResult;
        check(created.StatusCode==201 && createdBody.GetProperty("clientLinked").GetBoolean() && repeated is OkObjectResult
            && Json(repeated).GetProperty("reused").GetBoolean() && await db.LevantamientoSurveys.CountAsync()==1,
            "Factibilidades: recibe el levantamiento, lo liga por RFC y es idempotente por externalId");
        var first = await db.LevantamientoSurveys.AsNoTracking().SingleAsync();
        check(first.ClientId==client.Id && first.Email=="marta@nueva.test" && first.Rfc=="ABC010101XY1" && first.PdfBytes!.Length>5
            && LevantamientoSurveyService.ParseSections(first.SectionsJson) is [{ Title: "Internet dedicado", Items: [{ Heading: "Sitio" }, _, { IsLink: true }] }],
            "Factibilidades: guarda datos normalizados, PDF y secciones legibles");
        var badPdf = Input("lev-3","X"); badPdf.PdfBase64 = Convert.ToBase64String(Encoding.ASCII.GetBytes("no es pdf"));
        check(await controller.Survey(Input("lev 2","X"), default) is BadRequestObjectResult
            && await controller.Survey(badPdf, default) is BadRequestObjectResult
            && await controller.Survey(Input("lev-4","X",sitesName:"sitios.exe",sites:[1,2,3]), default) is BadRequestObjectResult
            && !await db.LevantamientoSurveys.AnyAsync(x => x.ExternalId != "lev-1"),
            "Factibilidades: rechaza externalId, PDF o archivo de sitios inválidos sin guardar nada");
        check(Json(await controller.Survey(Input("lev-5","Empresa Lev",code:"cli 100"), default)).GetProperty("clientLinked").GetBoolean()
            && Json(await controller.Survey(Input("lev-6","Prospecto",rfc:"PRO010101AA1"), default)).GetProperty("clientLinked").GetBoolean()
            && !Json(await controller.Survey(Input("lev-6b","Inactivo",rfc:"INA010101AA1"), default)).GetProperty("clientLinked").GetBoolean(),
            "Factibilidades: liga por número de cliente o RFC (incluye prospecto activo, nunca un cliente inactivo)");

        // ---------- Archivo de varios sitios ----------
        var csv = Encoding.UTF8.GetBytes("Dirección;MB;Contacto\nAv. Uno 10, CDMX;50;Pedro\nCalle Dos 5, GDL;100;\n");
        var csvSites = LevantamientoSurveyService.ReadSites("sitios.csv", csv);
        using var wb = new ClosedXML.Excel.XLWorkbook();
        var ws = wb.AddWorksheet("Sitios");
        ws.Cell(1,1).Value="Sitio"; ws.Cell(1,2).Value="Dirección completa"; ws.Cell(1,3).Value="Capacidad (MB)";
        ws.Cell(2,1).Value="Matriz"; ws.Cell(2,2).Value="Av. Tres 1, MTY"; ws.Cell(2,3).Value=200;
        using var ms = new MemoryStream(); wb.SaveAs(ms);
        var xlsxSites = LevantamientoSurveyService.ReadSites("sitios.xlsx", ms.ToArray());
        check(csvSites.Count==2 && csvSites[0]==new LevantamientoSite("Av. Uno 10, CDMX","50","Pedro") && csvSites[1].Capacity=="100"
            && xlsxSites is [{ Address: "Av. Tres 1, MTY", Capacity: "200", Notes: "Matriz" }]
            && LevantamientoSurveyService.ReadSites("x.xlsx",[1,2,3]).Count==0,
            "Factibilidades: lee sitios (dirección y MB) de CSV y Excel, y tolera archivos dañados");

        // Cliente y propuesta desde la factibilidad.
        var nuevo = Json(await controller.Survey(Input("lev-7","Nueva Empresa SA",rfc:"NUE010101AB2",sitesName:"sitios.xlsx",sites:ms.ToArray()), default));
        var nuevoId = nuevo.GetProperty("id").GetGuid();
        var hermano = Json(await controller.Survey(Input("lev-8","Nueva Empresa SA",rfc:"NUE010101AB2"), default)).GetProperty("id").GetGuid();
        using var zohoFixture = new FakeZohoBooks();
        using var zoho = new ZohoBooksEstimates(zohoFixture, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["ZohoBooks:DataCenter"] = "com", ["ZohoBooks:OrganizationId"] = "12", ["ZohoBooks:ClientId"] = "demo-client",
            ["ZohoBooks:ClientSecret"] = "demo-secret", ["ZohoBooks:RefreshToken"] = "demo-refresh"
        }).Build());
        var proposals = new SolutionProposalWorkflow(db, zoho);
        const string estimateId = "90072000000009901";
        var (sinCliente, sinClienteError) = await proposals.LinkAsync(null, nuevoId, estimateId, "u1", default);
        check(!nuevo.GetProperty("clientLinked").GetBoolean() && sinCliente==null && sinClienteError!.Contains("cliente") && zohoFixture.Requests == 0,
            "Factibilidades: no consulta Zoho ni crea propuesta sin cliente y dictamen viable");
        var (alta, _) = await surveys.CreateClientAsync(nuevoId, "u1");
        var altaDb = await db.Clients.AsNoTracking().Include(x => x.Contacts).SingleAsync(x => x.Id == alta!.Id);
        check(altaDb.ClientCode=="HN-0001" && altaDb.Name=="Nueva Empresa SA" && altaDb.Rfc=="NUE010101AB2" && altaDb.Kind==ClientKind.Moral
            && altaDb.Email=="marta@nueva.test" && altaDb.Municipality=="Monterrey" && altaDb.State=="Nuevo León" && altaDb.OwnerUserId=="u1"
            && altaDb.Contacts is [{ Name: "Marta Ruiz", IsPrimary: true, Role: "Compras" }]
            && await db.LevantamientoSurveys.CountAsync(x => (x.Id==nuevoId || x.Id==hermano) && x.ClientId==alta.Id)==2,
            "Factibilidades: crear cliente usa los datos del levantamiento y liga las otras factibilidades del mismo RFC");
        var (otraVez, otraVezError) = await surveys.CreateClientAsync(nuevoId, "u1");
        check(otraVez==null && otraVezError!=null && await db.Clients.CountAsync(x => x.Rfc=="NUE010101AB2")==1,
            "Factibilidades: no duplica el cliente si ya está ligado");
        // ---------- Dictamen de viabilidad (2.6.3) ----------
        var (sinDictamen, _) = await proposals.LinkAsync(null, nuevoId, estimateId, "u1", default);
        check(sinDictamen==null && !await db.ServiceOrders.AnyAsync(),
            "Dictamen: sin dictamen viable no se crea la propuesta aunque haya cliente");
        var todosSi = LevantamientoReview.Checks.ToDictionary(c => c.Key, c => (string?)LevantamientoReview.Yes);
        var pendientes = new Dictionary<string, string?> { ["cobertura"] = "si" };
        var conNo = new Dictionary<string, string?>(todosSi) { ["capacidad"] = "no" };
        check(await surveys.DecideAsync(nuevoId, true, pendientes, "", "u1") is { } e1 && e1.Contains("Pendientes")
            && await surveys.DecideAsync(nuevoId, true, conNo, "", "u1") is { } e2 && e2.Contains("Capacidad")
            && await surveys.DecideAsync(nuevoId, false, conNo, "corto", "u1") != null
            && (await db.LevantamientoSurveys.AsNoTracking().SingleAsync(x => x.Id == nuevoId)).DecidedAt == null,
            "Dictamen: viable exige todos los puntos sin \"No\"; no viable exige la causa");
        var causa = "Sin capacidad en el nodo <Norte> hasta enero.";
        check(await surveys.DecideAsync(nuevoId, false, conNo, causa, "u1") == null, "Dictamen: registra no viable con su causa");
        var noViable = await db.LevantamientoSurveys.AsNoTracking().SingleAsync(x => x.Id == nuevoId);
        var (noViableProposal, _) = await proposals.LinkAsync(null, nuevoId, estimateId, "u1", default);
        var cuerpoNo = LevantamientoReview.EmailBody(noViable, 2, true);
        check(noViable.Status==LevantamientoSurveyStatus.NotFeasible && noViable.DecidedByUserId=="u1"
            && LevantamientoReview.Parse(noViable.ReviewChecksJson).Count==LevantamientoReview.Checks.Count
            && noViableProposal==null && zohoFixture.Requests==0,
            "Dictamen: no viable detiene el flujo y no permite ligar propuesta");
        check(cuerpoNo.Contains("no viable por ahora") && cuerpoNo.Contains("&lt;Norte&gt;") && !cuerpoNo.Contains("<Norte>")
            && cuerpoNo.Contains("No disponible") && cuerpoNo.Contains("2 sitio(s)") && cuerpoNo.Contains("HN SOLUTIONS")
            && LevantamientoReview.EmailSubject(noViable).Contains("Resultado"),
            "Dictamen: el correo usa el formato homologado, explica la causa y escapa el texto");
        var correo = new CapturingEmail();
        var mailer = new LevantamientoDecisionMailer(db, correo, new DocumentNotificationRecipients(db));
        check(await mailer.SendAsync(nuevoId, "no-es-correo") != null && correo.Sent.Count == 0
            && await mailer.SendAsync(nuevoId, null) == null && correo.Sent is [{ To: "marta@nueva.test" }]
            && (await db.LevantamientoSurveys.AsNoTracking().SingleAsync(x => x.Id == nuevoId)).DecisionEmailSentAt != null,
            "Dictamen: envía el correo al contacto del levantamiento y registra el envío");
        check(await surveys.DecideAsync(nuevoId, true, todosSi, "Cobertura confirmada.", "u1") != null
            && await surveys.ReopenAsync(nuevoId, "Ya tenemos cobertura en el sitio.", "u2") == null
            && (await db.LevantamientoSurveys.AsNoTracking().SingleAsync(x => x.Id == nuevoId)) is { Status: LevantamientoSurveyStatus.InReview } reopened
            && LevantamientoSurveyService.DecisionHistory(reopened) is [{ Status: LevantamientoSurveyStatus.NotFeasible, ReopenedBy: "u2", EmailSentAt: not null }]
            && await surveys.DecideAsync(nuevoId, true, todosSi, "Cobertura confirmada.", "u1") == null
            && (await db.LevantamientoSurveys.AsNoTracking().SingleAsync(x => x.Id == nuevoId)) is { Status: LevantamientoSurveyStatus.Feasible, DecisionEmailSentAt: null }
            && LevantamientoReview.EmailBody(await db.LevantamientoSurveys.AsNoTracking().SingleAsync(x => x.Id == nuevoId), 0, false) is { } cuerpoSi
            && cuerpoSi.Contains("Proyecto viable") && !cuerpoSi.Contains("Adjuntamos"),
            "Dictamen: reapertura conserva decisión y envío anteriores, y admite un dictamen nuevo");

        zohoFixture.CustomerRfc = "ABC010101XY1";
        var (wrongProposalId, wrongLinkError) = await proposals.LinkAsync(null, nuevoId, estimateId, "u1", default);
        check(wrongProposalId == null && wrongLinkError != null && zohoFixture.ContactReads == 1
            && !await db.SolutionProposals.AnyAsync(x => x.SurveyId == nuevoId),
            "Propuestas: una estimación existente con RFC de otro cliente de Zoho no se vincula");
        zohoFixture.CustomerRfc = "nue010101ab2";
        var (proposalId, linkError) = await proposals.LinkAsync(null, nuevoId, estimateId, "u1", default);
        check(proposalId.HasValue && linkError==null && !await db.ServiceOrders.AnyAsync() && zohoFixture.ContactReads == 2
            && zohoFixture.TokenRequests == 1,
            "Propuestas: la factibilidad viable confirma el RFC, recupera estimación y PDF y conserva el token OAuth");
        var proposal = await db.SolutionProposals.SingleAsync(x => x.Id == proposalId);
        var requestsAfterLink = zohoFixture.Requests;
        check(proposal.EstimateNumber == "EST-100" && proposal.ClientId == alta.Id && proposal.PdfSha256?.Length == 64
            && (await proposals.LinkAsync(null, nuevoId, estimateId, "u1", default)).Id == proposalId && zohoFixture.Requests == requestsAfterLink,
            "Propuestas: registra cliente, PDF y hash e impide duplicar al volver a vincular");
        var originalPdf = proposal.PdfBytes!.ToArray();
        proposal.SigningIssuedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        zohoFixture.Status = "accepted";
        zohoFixture.Pdf = "%PDF-1.7 revision 2";
        check(await proposals.SyncAsync(proposal.Id, default) == null && proposal.ZohoStatus == "accepted"
            && proposal.PdfBytes!.SequenceEqual(originalPdf) && zohoFixture.TokenRequests == 1,
            "Propuestas: sincroniza estado con token reutilizado y conserva el PDF que se envió a firma");
        check(await surveys.ReopenAsync(nuevoId, "Otro cambio", "u2") is { } blocked && blocked.Contains("vigente")
            && await surveys.LinkClientAsync(nuevoId, client.Id, "u1")!=null
            && await surveys.LinkClientAsync(hermano, inactive.Id, "u1")!=null
            && await surveys.LinkClientAsync(hermano, client.Id, "u1")==null,
            "Factibilidades: conserva cliente con propuestas y bloquea reapertura mientras una propuesta esté vigente");
        check(await proposals.VoidAsync(proposal.Id, "Se ajustó el alcance.", "u2", default) == null
              && (await proposals.LinkAsync(null, nuevoId, estimateId, "u2", default)).Id is { } revisedId && revisedId != proposal.Id,
            "Propuestas: archiva la revisión y permite ligar una nueva sin borrar las evidencias previas");
        var mismoRfc = Json(await controller.Survey(Input("lev-9","Empresa Lev SA de CV",rfc:"ABC010101XY1"), default)).GetProperty("id").GetGuid();
        await db.LevantamientoSurveys.Where(x => x.Id == mismoRfc).ExecuteUpdateAsync(x => x.SetProperty(s => s.ClientId, (Guid?)null));
        db.ChangeTracker.Clear();
        var (existente, _) = await surveys.CreateClientAsync(mismoRfc, "u1");
        check(existente?.Id==client.Id && await db.Clients.CountAsync(x => x.Rfc=="ABC010101XY1")==1,
            "Factibilidades: crear cliente con un RFC ya registrado liga al existente en lugar de duplicar");
        await ZohoEstimateDeliveryTests.RunAsync(check);
    }

    private sealed class FakeZohoBooks : HttpMessageHandler, IHttpClientFactory
    {
        private const string CustomerId = "90072000000009902";
        public int Requests { get; private set; }
        public int ContactReads { get; private set; }
        public int TokenRequests { get; private set; }
        public string Status { get; set; } = "sent";
        public string Pdf { get; set; } = "%PDF-1.7 revision 1";
        public string CustomerRfc { get; set; } = "NUE010101AB2";

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var uri = request.RequestUri!;
            var isPdf = uri.Query.Contains("accept=pdf", StringComparison.Ordinal);
            string body;
            if (uri.Host == "accounts.zoho.com" && request.Method == HttpMethod.Post)
            {
                TokenRequests++;
                body = """{"access_token":"token-falso","expires_in":3600,"api_domain":"https://www.zohoapis.com"}""";
            }
            else if (request.Method != HttpMethod.Get)
                throw new InvalidOperationException("El vínculo de una propuesta consultada no debe escribir en Zoho.");
            else if (uri.AbsolutePath == $"/books/v3/contacts/{CustomerId}")
            {
                ContactReads++;
                body = JsonSerializer.Serialize(new
                {
                    code = 0, contact = new { contact_id = CustomerId, tax_reg_no = CustomerRfc, status = "active",
                        contact_type = "customer", contact_name = "Nombre comercial Zoho", currency_code = "MXN" }
                });
            }
            else
                body = isPdf ? Pdf : JsonSerializer.Serialize(new
                {
                    code = 0, estimate = new { estimate_id = uri.Segments.Last(), estimate_number = "EST-100", status = Status,
                        customer_name = "Nombre comercial Zoho", customer_id = CustomerId }
                });
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, isPdf ? "application/pdf" : "application/json")
            });
        }
    }

    private sealed class CapturingEmail : IEmailSender
    {
        public List<(string To, string Subject, string Body, string? Attachment)> Sent { get; } = [];
        public Task SendAsync(string toEmail, string subject, string htmlBody, byte[]? attachmentBytes = null, string? attachmentName = null,
            string? attachmentContentType = null, IReadOnlyCollection<string>? ccEmails = null)
        {
            Sent.Add((toEmail, subject, htmlBody, attachmentName));
            return Task.CompletedTask;
        }
    }
}

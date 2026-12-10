using global::System.Diagnostics;
using SystemAlias = global::System;
using IO = global::System.IO;
using HNControl.Web.Models;
using HNControl.Web.Services.SecurityManagement;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Npgsql;

namespace HNControl.Web.Pages.Admin.SystemPages;

[Authorize(Roles = AppRoles.Admin)]
public class BackupModel : PageModel
{
    private readonly IConfiguration _cfg;
    private readonly SgsiAuditWriter _audit;

    public BackupModel(IConfiguration cfg, SgsiAuditWriter audit)
    {
        _cfg = cfg;
        _audit = audit;
    }

    [TempData] public string? Error { get; set; }
    public async Task<IActionResult> OnPostDownloadAsync()
    {
        var conn = ResolveConnectionString();
        if (string.IsNullOrWhiteSpace(conn))
        {
            Error = "No se encontró una cadena de conexión válida (DefaultConnection / Default / Postgres).";
            return Page();
        }

        var cs = new NpgsqlConnectionStringBuilder(conn);
        var pgDump = await ResolvePgDumpPathAsync();
        if (string.IsNullOrWhiteSpace(pgDump) || (!IsCommandName(pgDump) && !IO.File.Exists(pgDump)))
        {
            Error = "No se encontró pg_dump en el servidor. Instala PostgreSQL client tools o configura Database:PgDumpPath.";
            return Page();
        }

        var psi = new ProcessStartInfo
        {
            FileName = pgDump,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { "--format=plain", "--no-owner", "--no-privileges", "--encoding=UTF8", "--no-password" })
            psi.ArgumentList.Add(arg);
        psi.Environment["PGHOST"] = cs.Host ?? "localhost";
        psi.Environment["PGPORT"] = cs.Port.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
        psi.Environment["PGUSER"] = cs.Username ?? "";
        psi.Environment["PGDATABASE"] = cs.Database ?? "";
        psi.Environment["PGPASSWORD"] = cs.Password ?? "";
        psi.Environment["PGSSLMODE"] = cs.SslMode switch
        {
            SslMode.VerifyCA => "verify-ca",
            SslMode.VerifyFull => "verify-full",
            _ => cs.SslMode.ToString().ToLowerInvariant()
        };

        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var output = new FileStream(IO.Path.Combine(IO.Path.GetTempPath(), $"hn-db-{Guid.NewGuid():N}.tmp"), options);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        using var process = new Process { StartInfo = psi };
        var started = false;
        var handedOff = false;
        try
        {
            started = process.Start();
            await Task.WhenAll(
                process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token),
                process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token),
                process.WaitForExitAsync(timeout.Token));
            var ok = process.ExitCode == 0 && output.Length > 0;
            await _audit.RecordAsync(User, "Control", "Backup.Export", "postgresql", ok, HttpContext.RequestAborted);
            if (!ok)
            {
                Error = "No se pudo generar el respaldo. Revisa el evento en la bitácora de seguridad.";
                return Page();
            }
            output.Position = 0;
            Response.Headers.CacheControl = "no-store";
            handedOff = true;
            return File(output, "application/sql", $"hncontrol_backup_{DateTime.UtcNow:yyyyMMdd_HHmmss}Z.sql");
        }
        catch (OperationCanceledException) when (!HttpContext.RequestAborted.IsCancellationRequested)
        {
            await _audit.RecordAsync(User, "Control", "Backup.Export", "postgresql", false, HttpContext.RequestAborted);
            Error = "El respaldo rebasó el tiempo de la operación. Usa el respaldo programado para bases grandes.";
            return Page();
        }
        finally
        {
            if (started && !process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
            if (!handedOff) await output.DisposeAsync();
        }
    }

    private async Task<string?> ResolvePgDumpPathAsync()
    {
        var configured = (_cfg["Database:PgDumpPath"] ?? SystemAlias.Environment.GetEnvironmentVariable("PG_DUMP_PATH") ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(configured) && (IO.File.Exists(configured) || IsCommandName(configured)))
            return configured;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "where" : "which",
                Arguments = "pg_dump",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = new Process { StartInfo = psi };
            p.Start();
            var output = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            var first = output.Split(new[] { '\r', '\n' }, SystemAlias.StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(x => IO.File.Exists(x));
            if (!string.IsNullOrWhiteSpace(first)) return first;
        }
        catch { }

        var fromPath = FindInPath(OperatingSystem.IsWindows() ? "pg_dump.exe" : "pg_dump");
        if (!string.IsNullOrWhiteSpace(fromPath)) return fromPath;

        var candidates = new List<string>();
        if (!OperatingSystem.IsWindows())
        {
            candidates.Add("/usr/bin/pg_dump");
            candidates.Add("/usr/local/bin/pg_dump");
            candidates.Add("/usr/lib/postgresql/16/bin/pg_dump");
            candidates.Add("/usr/lib/postgresql/15/bin/pg_dump");
            candidates.Add("/usr/lib/postgresql/14/bin/pg_dump");
        }

        void AddFromBase(string? basePath)
        {
            if (string.IsNullOrWhiteSpace(basePath) || !IO.Directory.Exists(basePath)) return;
            foreach (var dir in IO.Directory.GetDirectories(basePath, "*", IO.SearchOption.TopDirectoryOnly))
            {
                var path = IO.Path.Combine(dir, "bin", "pg_dump.exe");
                if (IO.File.Exists(path)) candidates.Add(path);
            }
        }

        AddFromBase(IO.Path.Combine(SystemAlias.Environment.GetFolderPath(SystemAlias.Environment.SpecialFolder.ProgramFiles), "PostgreSQL"));
        AddFromBase(IO.Path.Combine(SystemAlias.Environment.GetFolderPath(SystemAlias.Environment.SpecialFolder.ProgramFilesX86), "PostgreSQL"));
        AddFromBase(IO.Path.Combine("C:\\", "PostgreSQL"));
        candidates.Add(IO.Path.Combine(SystemAlias.Environment.GetFolderPath(SystemAlias.Environment.SpecialFolder.ProgramFiles), "pgAdmin 4", "runtime", "pg_dump.exe"));
        candidates.Add(IO.Path.Combine(SystemAlias.Environment.GetFolderPath(SystemAlias.Environment.SpecialFolder.ProgramFilesX86), "pgAdmin 4", "runtime", "pg_dump.exe"));

        return candidates.OrderByDescending(x => x).FirstOrDefault();
    }

    private static bool IsCommandName(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        return !value.Contains(IO.Path.DirectorySeparatorChar) && !value.Contains(IO.Path.AltDirectorySeparatorChar);
    }

    private static string? FindInPath(string fileName)
    {
        var path = SystemAlias.Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path)) return null;
        foreach (var chunk in path.Split(IO.Path.PathSeparator, SystemAlias.StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = IO.Path.Combine(chunk.Trim(), fileName);
                if (IO.File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    private string? ResolveConnectionString()
    {
        var c1 = _cfg.GetConnectionString("DefaultConnection");
        if (!string.IsNullOrWhiteSpace(c1)) return c1;

        var c2 = _cfg.GetConnectionString("Default");
        if (!string.IsNullOrWhiteSpace(c2)) return c2;

        var c3 = _cfg.GetConnectionString("Postgres");
        if (!string.IsNullOrWhiteSpace(c3)) return c3;

        var c4 = _cfg["ConnectionStrings:DefaultConnection"];
        if (!string.IsNullOrWhiteSpace(c4)) return c4;

        var c5 = _cfg["ConnectionStrings:Default"];
        if (!string.IsNullOrWhiteSpace(c5)) return c5;

        var c6 = _cfg["ConnectionStrings:Postgres"];
        if (!string.IsNullOrWhiteSpace(c6)) return c6;

        return null;
    }
}




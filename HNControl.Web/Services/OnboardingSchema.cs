using Microsoft.EntityFrameworkCore;
using HNControl.Web.Data;

namespace HNControl.Web.Services;

public static class OnboardingSchema
{
    // Keep the manual migrations and the scripts executed at boot identical.
    public static async Task EnsureAsync(ApplicationDbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            var connection = db.Database.GetDbConnection();
            foreach (var file in new[] { "20261204_solution_proposals.sql", "20261204_solution_proposals_signing.sql",
                "20261204_project_workspaces.sql", "20261204_zoho_books_connections.sql", "20261204_zoho_estimate_delivery.sql",
                "20261204_standalone_estimates.sql", "20261204_zoho_invoice_draft_operations.sql", "20261204_zoho_recurring_invoices.sql",
                "20261204_zoho_invoice_actions.sql", "20261205_project_handovers.sql", "20261205_project_plan_baselines.sql",
                "20261205_project_plan_executions.sql", "20261205_project_reminder_dispatches.sql",
                "20261210_zoho_client_bindings.sql", "20261210_zoho_preliminary_estimates.sql", "20261212_zoho_client_billing_profile.sql" })
            {
                using var stream = typeof(OnboardingSchema).Assembly.GetManifestResourceStream($"HNControl.Web.Sql.{file}")
                    ?? throw new InvalidOperationException($"Falta el script {file} en la aplicación.");
                using var reader = new StreamReader(stream);
                await using var command = connection.CreateCommand();
                command.CommandText = await reader.ReadToEndAsync();
                await command.ExecuteNonQueryAsync();
            }
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }
}

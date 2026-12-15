using HNControl.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace HNControl.Web.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261215000100_AddEmployeeWelcomeAndLoanPlan")]
public class AddEmployeeWelcomeAndLoanPlan : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>("AutomaticInstallments", "EmployeeDeductions", nullable: false, defaultValue: false);
        migrationBuilder.AddColumn<DateTime>("WelcomeStartedAt", "EmployeeProfiles", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<DateTime>("WelcomeSentAt", "EmployeeProfiles", type: "timestamp with time zone", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("AutomaticInstallments", "EmployeeDeductions");
        migrationBuilder.DropColumn("WelcomeStartedAt", "EmployeeProfiles");
        migrationBuilder.DropColumn("WelcomeSentAt", "EmployeeProfiles");
    }
}

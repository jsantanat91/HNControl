
using HNControl.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HNControl.Web.Pages.Projects;

[Authorize(Roles = AppRoles.Admin + "," + AppRoles.SuperAdmin)]
public class CloseModel : PageModel
{
    [BindProperty(SupportsGet = true)]
    public Guid ProjectId { get; set; }

    public string Title { get; set; } = "";

    public IActionResult OnGet(Guid id) => RedirectToPage("./Workspace", null, new { id }, "go-live");

    public IActionResult OnPost() => RedirectToPage("./Workspace", null, new { id = ProjectId }, "go-live");
}

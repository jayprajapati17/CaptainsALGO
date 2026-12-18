using Microsoft.AspNetCore.Mvc;

namespace Dashboard.Controllers;

public sealed class HomeController : Controller
{
    [Microsoft.AspNetCore.Authorization.AllowAnonymous]
    public IActionResult Error() => View();
}
using Microsoft.AspNetCore.Mvc;

namespace Boxy.Web.Controllers;

public class HomeController : Controller
{
    [HttpGet("/")]
    public IActionResult Index()
    {
        return Redirect("/dashboard");
    }

    [Route("/error")]
    public IActionResult Error()
    {
        return View("StatusPage", StatusCodes.Status500InternalServerError);
    }

    // Friendly page for any error status (404 etc.) - reached via UseStatusCodePagesWithReExecute
    // so a missing upload box or video shows a message instead of a blank screen. Any method: a failed POST
    // is re-executed as a POST, and would otherwise turn into a 405.
    [Route("/status/{code:int}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Status(int code)
    {
        Response.StatusCode = code;
        return View("StatusPage", code);
    }
}

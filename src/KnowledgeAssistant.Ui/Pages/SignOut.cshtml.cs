using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAssistant.Ui.Pages;

public sealed class SignOutModel(ILogger<SignOutModel> logger) : PageModel
{
    public IActionResult OnPost()
    {
        logger.LogInformation("Sign-out requested. Authenticated cookie session present: {IsAuthenticated}",
            User.Identity?.IsAuthenticated == true);

        return SignOut(
            new AuthenticationProperties { RedirectUri = "/SignedOut" },
            // Read the ID token from the server-side ticket before cookie sign-out removes that ticket.
            OpenIdConnectDefaults.AuthenticationScheme,
            CookieAuthenticationDefaults.AuthenticationScheme);
    }
}

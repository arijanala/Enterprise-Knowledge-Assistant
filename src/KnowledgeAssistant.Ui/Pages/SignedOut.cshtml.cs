using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAssistant.Ui.Pages;

[AllowAnonymous]
public sealed class SignedOutModel : PageModel;

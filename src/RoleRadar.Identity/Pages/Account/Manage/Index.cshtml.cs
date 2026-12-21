using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace RoleRadar.Identity.Pages.Account.Manage;

/// <summary>
/// Feature 016 (FR-013). The signed-in account area's overview: how the owner can sign in, in plain words, and links to the three pages that
/// change a credential. It needs a sign-in but not a recent one (it changes nothing), and it shows no credential material. The pages it
/// links to enforce the recent sign-in gate themselves.
/// </summary>
[Authorize]
public class IndexModel(UserManager<IdentityUser<Guid>> users) : PageModel
{
    public int PasskeyCount { get; private set; }

    [TempData]
    public string? StatusMessage { get; set; }

    public string PasskeySummary => PasskeyCount switch
    {
        0 => "No passkeys yet",
        1 => "1 passkey",
        _ => $"{PasskeyCount} passkeys",
    };

    public async Task<IActionResult> OnGetAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        PasskeyCount = (await users.GetPasskeysAsync(user)).Count;
        return Page();
    }
}

using Microsoft.AspNetCore.Components;
using static Microsoft.AspNetCore.Components.Web.RenderMode;

namespace Auth.Web.Components;

public partial class App : ComponentBase
{
    [Inject]
    private IWebHostEnvironment HostEnvironment { get; set; } = null!;

    [CascadingParameter]
    private HttpContext HttpContext { get; set; } = default!;

    private bool IsTestEnvironment => !HostEnvironment.IsProduction();

    private IComponentRenderMode? RenderModeForPage =>
        HttpContext.Request.Path.StartsWithSegments("/Account")
            ? null
            : InteractiveServer;
}

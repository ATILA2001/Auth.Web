using Microsoft.AspNetCore.Components;

namespace Auth.Web.Components.Layout
{
    public partial class MainLayout : LayoutComponentBase
    {
        [Inject] private IWebHostEnvironment HostEnvironment { get; set; } = null!;

        private bool IsTestEnvironment => !HostEnvironment.IsProduction();
    }
}

using Agnosia.Infrastructure;
using Xunit;

namespace Agnosia.Unit.Views;

[CollectionDefinition(DisableParallelization = true)]
public sealed class AppStartupCollection;

[Collection<AppStartupCollection>]
public sealed class AppStartupTests
{
    [Fact]
    public void Suppressed_startup_skips_dashboard_resources_and_styles()
    {
        var startup = ServiceRegistry.GetRequiredService<AppStartupState>();
        var previous = startup.SuppressPrimaryUiStartup;
        try
        {
            startup.SuppressPrimaryUiStartup = true;
            var app = new App();

            app.Initialize();

            Assert.Empty(app.Styles);
            Assert.Empty(app.Resources.MergedDictionaries);
        }
        finally
        {
            startup.SuppressPrimaryUiStartup = previous;
        }
    }
}

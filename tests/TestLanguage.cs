using System.Globalization;
using System.Runtime.CompilerServices;
using WitchDrawer.Core.Localization;

namespace WitchDrawer.Tests;

internal static class TestLanguage
{
    // Message assertions use Chinese resources on every runner. Localization
    // tests still select English explicitly and restore the previous language.
    [ModuleInitializer]
    internal static void Initialize()
    {
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.GetCultureInfo(AppLanguage.SimplifiedChinese);
        Strings.SetLanguage(AppLanguage.SimplifiedChinese);
    }
}

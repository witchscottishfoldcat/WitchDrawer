using System.Xml.Linq;

namespace WitchDrawer.App.Tests;

internal static class TestXaml
{
    internal static void QualifyAttachedProperties(XElement root)
    {
        // Attached properties keep the original XName even after changing xmlns.
        foreach (var property in root.DescendantsAndSelf().Attributes()
            .Where(a => a.Name.NamespaceName.StartsWith("clr-namespace:", StringComparison.Ordinal)
                && !a.Name.NamespaceName.Contains(";assembly=", StringComparison.Ordinal)).ToArray())
        {
            var qualified = XName.Get(property.Name.LocalName, property.Name.NamespaceName + ";assembly=WitchDrawer.App");
            property.Parent!.SetAttributeValue(qualified, property.Value);
            property.Remove();
        }
    }
}

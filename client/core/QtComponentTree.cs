using System.Text;
using System.Xml.Linq;

namespace Wpilib.Installer;

internal static class QtComponentTree
{
    internal static void Flatten(string path, string element)
    {
        Files.RejectLink(path);
        var xml = Files.Xml(path);
        bool changed = false;
        foreach (var package in xml.Root!.Elements(element))
        {
            string id = package.Element("Name")?.Value ?? "";
            Archive.Require(id.Length > 0, "Qt component has no identity");
            // Dotted package IDs are identities, not implicit dependencies. Qt
            // otherwise installs/removes children absent from the reviewed plan.
            // A separate flat tree name preserves IDs and explicit dependencies.
            string name = "wpilib_manager_" + Storage.Hash(Encoding.UTF8.GetBytes(id));
            var previous = package.Elements("TreeName").ToArray();
            if (
                previous.Length == 1
                && previous[0].Value == name
                && previous[0].Attribute("moveChildren")?.Value == "false"
            )
                continue;
            foreach (var node in previous)
                node.Remove();
            package.Add(new XElement("TreeName", new XAttribute("moveChildren", "false"), name));
            changed = true;
        }
        if (changed)
            DurableFile.Write(
                path,
                Encoding.UTF8.GetBytes(xml.ToString(SaveOptions.DisableFormatting))
            );
    }
}

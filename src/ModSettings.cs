using System;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace SlotGuard;

internal enum ProtectionScope
{
    BackpackOnly,
    ContainersAndVehiclesOnly,
    Both,
}

internal static class ModSettings
{
    internal const string FileName = "Settings.xml";
    private const long MaxSettingsCharacters = 4096;

    internal static ProtectionScope Load(string modDirectory)
    {
        string path = Path.Combine(modDirectory, FileName);
        try
        {
            using Stream stream = File.OpenRead(path);
            return Read(stream);
        }
        catch (FileNotFoundException)
        {
            Log.Out($"[SlotGuard] {path} is missing; using the packaged default.");
            return LoadDefault();
        }
        catch (Exception exception) when (exception is XmlException || exception is FormatException)
        {
            throw new FormatException($"Invalid settings in '{path}': {exception.Message}", exception);
        }
    }

    internal static ProtectionScope LoadDefault()
    {
        using Stream stream = typeof(ModSettings).Assembly.GetManifestResourceStream("SlotGuard.Settings.xml")
            ?? throw new InvalidOperationException("Embedded default settings are missing.");
        return Read(stream);
    }

    internal static ProtectionScope Read(Stream stream)
    {
        using XmlReader reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxSettingsCharacters,
        });
        XElement root = XDocument.Load(reader).Root ?? throw new FormatException("Settings have no root element.");
        if (root.Name != "SlotGuard" || root.Attributes().Count() != 1 || root.Attribute("scope") == null
            || root.Elements().Any() || !string.IsNullOrWhiteSpace(root.Value))
        {
            throw new FormatException("Expected <SlotGuard scope=\"Both\" /> with no additional attributes or elements.");
        }

        return root.Attribute("scope")!.Value switch
        {
            nameof(ProtectionScope.BackpackOnly) => ProtectionScope.BackpackOnly,
            nameof(ProtectionScope.ContainersAndVehiclesOnly) => ProtectionScope.ContainersAndVehiclesOnly,
            nameof(ProtectionScope.Both) => ProtectionScope.Both,
            _ => throw new FormatException("scope must be BackpackOnly, ContainersAndVehiclesOnly or Both."),
        };
    }
}

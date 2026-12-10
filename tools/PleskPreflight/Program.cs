using System.Text.Json;
using System.Xml;
using Esc.Panel.Core;

if (args.Length is not (1 or 6) || args.Length == 6 && args[0] != "stage")
{ Console.Error.WriteLine("Usage: PleskPreflight <export.zip> | stage <export.zip> <export-sha256> <website-zip-entry> <sql-bak-entry> <new-output-directory>"); return 2; }
try
{
    Console.WriteLine(JsonSerializer.Serialize(args.Length == 1
        ? (object)PleskArchivePreflight.Inspect(args[0])
        : PleskStagingPlan.Stage(args[1],args[2],args[3],args[4],args[5])));
    return 0;
}
catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or OverflowException or XmlException)
{ Console.Error.WriteLine(ex.Message); return 1; }

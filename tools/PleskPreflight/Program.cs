using System.Text.Json;
using System.Xml;
using Esc.Panel.Core;

if (args.Length != 1) { Console.Error.WriteLine("Usage: PleskPreflight <export.zip>"); return 2; }
try { Console.WriteLine(JsonSerializer.Serialize(PleskArchivePreflight.Inspect(args[0]))); return 0; }
catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or OverflowException or XmlException)
{ Console.Error.WriteLine(ex.Message); return 1; }

using System;
using System.IO;
using System.Xml;

namespace DatabaseLib
{
    /// <summary>Shared XML configuration for the .NET Framework applications.</summary>
    public static class ScadaConfig
    {
        public static readonly string FilePath = ConfigPaths.Resolve("scada.xml");

        public static XmlDocument Load()
        {
            var document = new XmlDocument();
            document.XmlResolver = null;
            document.Load(FilePath);
            var root = document.DocumentElement;
            if (root == null || root.Name != "Scada" ||
                root["Host"] == null || root["Database"] == null ||
                root["Server"] == null || root["Client"] == null)
                throw new InvalidDataException("Invalid scada.xml: expected Scada with Host, Database, Server and Client sections.");
            var database = root["Database"];
            if (string.IsNullOrWhiteSpace(database.GetAttribute("Type")) ||
                string.IsNullOrWhiteSpace(database.GetAttribute("ConnectionString")))
                throw new InvalidDataException("scada.xml requires Database.Type and Database.ConnectionString.");
            return document;
        }

        public static XmlReader OpenSection(string name)
        {
            return new XmlNodeReader(Load().DocumentElement[name]);
        }

        public static void SaveClient(string clientXml)
        {
            var document = Load();
            var client = new XmlDocument();
            client.XmlResolver = null;
            client.LoadXml(clientXml);
            document.DocumentElement.ReplaceChild(
                document.ImportNode(client.DocumentElement, true),
                document.DocumentElement["Client"]);

            // Do not truncate the only configuration file if saving fails.
            string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                document.Save(temporary);
                File.Replace(temporary, FilePath, null);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
    }
}

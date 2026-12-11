using MySql.Data.MySqlClient;
using System;
using System.Data;
using System.Data.Common;
using System.Data.SqlClient;
using System.Data.SQLite;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;

namespace DatabaseLib
{
    public static class ConfigPaths
    {
        // Use the same configuration directory in the designer, TagConfig, gateway and client.
        public static readonly bool IsDesigner = IsDesignerProcess();
        public static readonly string DirectoryPath = FindDirectory();

        private static bool IsDesignerProcess()
        {
            using (var process = Process.GetCurrentProcess())
                return string.Equals(process.ProcessName, "XDesProc", StringComparison.OrdinalIgnoreCase);
        }

        private static string FindDirectory([CallerFilePath] string sourceFile = "")
        {
            string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            string sourceDirectory = null;
            // VS2019 loads designer assemblies from ShadowCache, outside the repository.
            // CallerFilePath is supplied by the compiler when DataHelper is built locally.
            if (IsDesigner && Path.IsPathRooted(sourceFile))
                sourceDirectory = Path.GetDirectoryName(sourceFile);

            // Only the designer uses the build-time source path. Published applications
            // must resolve their own DataConfig, not a directory on the build machine.
            foreach (string start in new[] { sourceDirectory, baseDirectory })
            {
                if (string.IsNullOrEmpty(start))
                    continue;
                for (DirectoryInfo dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
                {
                    string candidate = Path.Combine(dir.FullName, "DataConfig");
                    if (File.Exists(Path.Combine(candidate, "scada.xml")))
                        return candidate;
                }
            }
            return Path.Combine(baseDirectory, "DataConfig");
        }

        public static string Resolve(string path)
        {
            return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(DirectoryPath, path));
        }
    }

    public static class DataHelper
    {
        static string m_ConnStr = @"Data Source=.\SQLEXPRESS;Initial Catalog=SharpSCADA;Integrated Security=True";
        static string m_Path = ConfigPaths.Resolve("History");
        static string m_host = Environment.MachineName;
        static string m_type = "MSSQL";
        #region GetInstance
        private static IDataFactory _ins;

        public static IDataFactory Instance
        {
            get
            {
                return _ins;
            }
        }

        public static string HostName
        {
            get { return m_host; }
        }

        public static string ConnectString
        {
            get { return m_ConnStr; }
        }

        public static string HdaPath
        {
            get { return m_Path; }
        }
        #endregion
        /// <summary>  
        /// 数据库工厂构造函数  
        /// </summary>  
        /// <param name="dbtype">数据库枚举</param>  
        static DataHelper()
        {
            try
            {
                var config = ScadaConfig.Load().DocumentElement;
                var host = config["Host"];
                var database = config["Database"];
                m_host = host.GetAttribute("Address");
                m_type = database.GetAttribute("Type");
                m_ConnStr = database.GetAttribute("ConnectionString");
                string archive = database.GetAttribute("Archive");
                m_Path = ConfigPaths.Resolve(string.IsNullOrWhiteSpace(archive) ? "History" : archive);
                IPAddress addr;
                if (string.IsNullOrEmpty(m_host) || !IPAddress.TryParse(m_host, out addr))
                {
                    m_host = Environment.MachineName;
                }
                switch (m_type.ToUpper())
                {
                    case "MSSQL":
                        _ins = new MssqlFactory();
                        break;
                    case "SQLITE":
                        if (ConfigPaths.IsDesigner)
                            SQLiteFactory.PreloadDesignerNativeLibrary();
                        var builder = new SQLiteConnectionStringBuilder(m_ConnStr);
                        builder.DataSource = ConfigPaths.Resolve(builder.DataSource);
                        builder.FailIfMissing = true;
                        builder["DateTimeFormatString"] = "yyyy-MM-dd HH:mm:ss.fff";
                        m_ConnStr = builder.ConnectionString;
                        string script = ConfigPaths.Resolve("init.sql");
                        if (!File.Exists(script)) script = ConfigPaths.Resolve("../Database/SQLite/init.sql");
                        _ins = new SQLiteFactory(m_ConnStr, script);
                        break;
                    case "MYSQL":
                        _ins = new MysqlFactory();
                        break;
                    default:
                        throw new InvalidDataException("Unsupported database type: " + m_type);
                }
            }
            catch (Exception e)
            {
                AddErrorLog(e);
                throw;
            }
        }

        public static DbParameter CreateParam(string paramName, SqlDbType dbType, object objValue, int size = 0, ParameterDirection direction = ParameterDirection.Input)
        {
            return _ins.CreateParam(paramName, dbType, objValue, size, direction);
        }

        public static string DataTableToCsv(DataTable table)
        {
            //以半角逗号（即,）作分隔符，列为空也要表达其存在。  
            //列内容如存在半角逗号（即,）则用半角引号（即""）将该字段值包含起来。  
            //列内容如存在半角引号（即"）则应替换成半角双引号（""）转义，并用半角引号（即""）将该字段值包含起来。  
            StringBuilder sb = new StringBuilder();
            DataColumn colum;
            foreach (DataRow row in table.Rows)
            {
                for (int i = 0; i < table.Columns.Count; i++)
                {
                    colum = table.Columns[i];
                    if (i != 0) sb.Append(",");
                    var txt = row[colum] == null ? "" : row[colum].ToString();
                    if (colum.DataType == typeof(string) && txt.Contains(","))
                    {
                        sb.Append("\"" + txt.Replace("\"", "\"\"") + "\"");
                    }
                    else sb.Append(txt);
                }
                sb.AppendLine();
            }
            return sb.ToString();
        }

        public static string ReaderToCsv(IDataReader reader)
        {  
            StringBuilder sb = new StringBuilder();
            var colcount = reader.FieldCount;
            while (reader.Read())
            {
                for (int i = 0; i < colcount; i++)
                {
                    if (i != 0) sb.Append(",");
                    var txt = reader[i] == null ? "" : reader[i].ToString();
                    if (txt.Contains(","))
                    {
                        sb.Append("\"" + txt.Replace("\"", "\"\"") + "\"");
                    }
                    else sb.Append(txt);
                }
                sb.AppendLine();
            }
            return sb.ToString();
        }

        public static void AddErrorLog(Exception e)
        {
            DiagnosticLog.Write("DataHelper", e.ToString());
        }

        public static string GetNullableString(this DbDataReader reader, int index)
        {
            SqlDataReader dataReader = reader as SqlDataReader;
            if (dataReader != null)
            {
                var svr = dataReader.GetSqlString(index);
                return svr.IsNull ? null : svr.Value;
            }
            else return reader.IsDBNull(index) ? null : reader.GetString(index);
        }

        public static DateTime? GetNullableTime(this DbDataReader reader, int index)
        {
            SqlDataReader dataReader = reader as SqlDataReader;
            if (dataReader == null) return reader.IsDBNull(index) ? (DateTime?)null : reader.GetDateTime(index);
            var svr = dataReader.GetSqlDateTime(index);
            return svr.IsNull ? default(Nullable<DateTime>) : svr.Value;
        }

        public static int GetTimeTick(this DbDataReader reader, int index)
        {
            SqlDataReader dataReader = reader as SqlDataReader;
            if (dataReader != null)
            {
                return dataReader.GetSqlDateTime(index).TimeTicks;
            }
            var datetime = reader.GetDateTime(index);
            var value = datetime.Subtract(new DateTime(1900, 1, 1));
            long num2 = value.Ticks - value.Days * 864000000000;
            if (num2 < 0)
                num2 += 864000000000;
            int num3 = (int)(num2 / 10000.0 * 0.3 + 0.5);
            if (num3 > 300 * 60 * 60 * 24 - 1)
                num3 = 0;
            return num3;
        }

        public static object GetSqlValue(this DbDataReader reader, int index)
        {
            SqlDataReader dataReader = reader as SqlDataReader;
            if (dataReader != null)
            {
                return dataReader.GetSqlValue(index);
            }
            var mq = reader as MySqlDataReader;
            if (mq != null)
            {
                return mq.GetValue(index);
            }
            return reader.GetValue(index);
        }
    }
}

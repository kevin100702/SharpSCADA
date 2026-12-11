using System;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Data.SqlClient;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

namespace DatabaseLib
{
    // SQLite implementation of the original IDataFactory contract. No changes to DataService.
    public sealed class SQLiteFactory : IDataFactory
    {
        private readonly string connectionString;

        // VS2019 shadow-copies managed assemblies without guaranteeing that their
        // native siblings remain beside them. Use the matching restored package
        // from this local build rather than changing PATH or the designer's folders.
        internal static void PreloadDesignerNativeLibrary()
        {
            var nativeRoot = typeof(SQLiteFactory).Assembly
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .Single(attribute => attribute.Key == "SQLiteNativeDirectory").Value;
            string architecture = Environment.Is64BitProcess ? "x64" : "x86";
            string path = Path.Combine(nativeRoot, architecture, "SQLite.Interop.dll");
            if (!File.Exists(path))
                throw new FileNotFoundException("SQLite native library is missing. Restore NuGet packages and rebuild DataHelper.", path);

            // LOAD_WITH_ALTERED_SEARCH_PATH also searches the selected library's
            // directory for its dependencies. Keep the handle for process lifetime.
            if (LoadLibraryEx(path, IntPtr.Zero, 0x00000008) == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                throw new Win32Exception(error, "Cannot load SQLite native library: " + path
                    + " (" + architecture + ", " + new Win32Exception(error).Message + ")");
            }
        }

        [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern IntPtr LoadLibraryEx(string fileName, IntPtr file, uint flags);

        public SQLiteFactory(string connectionString, string initializationScript)
        {
            this.connectionString = connectionString;
            var builder = new SQLiteConnectionStringBuilder(connectionString);
            if (File.Exists(builder.DataSource))
                return;

            // Create a complete temporary database first, then publish without overwriting.
            // The designer and the gateway can be started together on a fresh checkout.
            string script = File.ReadAllText(initializationScript);
            string target = builder.DataSource;
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                builder.DataSource = temporary;
                builder.FailIfMissing = false;
                builder.Pooling = false;
                using (var connection = new SQLiteConnection(builder.ConnectionString))
                {
                    connection.Open();
                    using (var transaction = connection.BeginTransaction())
                    using (var command = new SQLiteCommand(script, connection, transaction))
                    {
                        command.ExecuteNonQuery();
                        transaction.Commit();
                    }
                }
                try
                {
                    File.Move(temporary, target);
                }
                catch (IOException)
                {
                    if (!File.Exists(target)) throw;
                }
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        private SQLiteConnection Open()
        {
            var connection = new SQLiteConnection(connectionString);
            try
            {
                connection.Open();
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        public void CallException(string message)
        {
            DataHelper.AddErrorLog(new InvalidOperationException(message));
        }

        public bool ConnectionTest()
        {
            try
            {
                using (var connection = Open())
                using (var command = new SQLiteCommand("SELECT 1", connection))
                    return Convert.ToInt32(command.ExecuteScalar()) == 1;
            }
            catch (Exception e)
            {
                CallException(e.Message);
                return false;
            }
        }

        // Keep SqlDbType at the existing interface boundary. Output parameters are handled explicitly
        // by GetEventTime; no attempt is made to emulate arbitrary SQL Server stored procedures.
        public DbParameter CreateParam(string paramName, SqlDbType dbType, object objValue, int size = 0,
            ParameterDirection direction = ParameterDirection.Input)
        {
            return new SqlParameter(paramName, dbType, size)
            {
                Value = objValue ?? DBNull.Value,
                Direction = direction
            };
        }

        private static SQLiteCommand Command(SQLiteConnection connection, string sql, DbParameter[] parameters)
        {
            var command = new SQLiteCommand(sql, connection);
            if (parameters != null)
            {
                foreach (var parameter in parameters)
                {
                    if ((parameter.Direction == ParameterDirection.Input || parameter.Direction == ParameterDirection.InputOutput)
                        && sql.IndexOf(parameter.ParameterName, StringComparison.OrdinalIgnoreCase) >= 0)
                        command.Parameters.AddWithValue(parameter.ParameterName, parameter.Value ?? DBNull.Value);
                }
            }
            return command;
        }

        private static DbParameter Parameter(DbParameter[] parameters, string name)
        {
            return parameters.First(p => string.Equals(p.ParameterName, name, StringComparison.OrdinalIgnoreCase));
        }

        private static string ProcedureSql(string name, DbParameter[] parameters)
        {
            switch (name.ToUpperInvariant())
            {
                case "INITSERVER":
                    int type = Convert.ToInt32(Parameter(parameters, "@TYPE").Value);
                    string sql = "";
                    if (type != 1)
                    {
                        sql += "SELECT DriverID,PropertyName,PropertyValue FROM Argument;";
                        sql += "SELECT M.DriverID,M.DriverName,R.AssemblyName,R.ClassFullName FROM Meta_Driver M INNER JOIN RegisterModule R ON M.DriverType=R.DriverID;";
                    }
                    sql += "SELECT COUNT(*) FROM Meta_Tag;";
                    sql += "SELECT TagID,GroupID,RTRIM(TagName),Address,DataType,DataSize,Archive,Maximum,Minimum,Cycle FROM Meta_Tag WHERE IsActive=1;";
                    if (type != 1)
                        sql += "SELECT DriverID,GroupName,GroupID,UpdateRate,DeadBand,IsActive FROM Meta_Group;";
                    if (type == 0)
                        sql += "SELECT Source FROM Meta_Condition WHERE EventType=2;";
                    if (type != 2)
                        sql += "SELECT TypeID,Source,AlarmType,A.IsEnabled,ConditionType,Para,COALESCE(Comment,''),DeadBand,Delay,SubAlarmType,Threshold,Severity,COALESCE(Message,''),B.IsEnable FROM Meta_Condition A LEFT JOIN Meta_SubCondition B ON A.TypeID=B.ConditionID WHERE EventType<>2 ORDER BY TypeID;";
                    return sql + "SELECT ScaleID,ScaleType,EUHi,EULo,RawHi,RawLo FROM Meta_Scale;";
                case "GETALARM":
                    return "SELECT StartTime,AlarmText,AlarmValue,SubAlarmType,Severity,ConditionID,Source,Duration FROM Log_Alarm WHERE StartTime BETWEEN @StartTime AND @EndTime ORDER BY StartTime;";
                case "READHDATA":
                    return Parameter(parameters, "@ID").Value == DBNull.Value
                        ? "SELECT ID,TimeStamp,Value,M.DataType FROM Log_HData L INNER JOIN Meta_Tag M ON L.ID=M.TagID WHERE TimeStamp BETWEEN @STARTTIME AND @ENDTIME ORDER BY ID,TimeStamp;"
                        : "SELECT TimeStamp,Value,M.DataType FROM Log_HData L INNER JOIN Meta_Tag M ON L.ID=M.TagID WHERE ID=@ID AND TimeStamp BETWEEN @STARTTIME AND @ENDTIME ORDER BY TimeStamp;";
                case "WRITEHDATA":
                    return "DELETE FROM Log_HData WHERE ID IN (SELECT TagID FROM Meta_Tag WHERE DataType=11);"
                        + "SELECT COUNT(*),COUNT(DISTINCT ID) FROM Log_HData WHERE date(TimeStamp)=date(@DATE);"
                        + "SELECT H.ID,T.DataType,H.C FROM (SELECT ID,COUNT(*) C FROM Log_HData WHERE date(TimeStamp)=date(@DATE) GROUP BY ID) H INNER JOIN Meta_Tag T ON H.ID=T.TagID ORDER BY H.ID;"
                        + "SELECT TimeStamp,Value FROM Log_HData WHERE date(TimeStamp)=date(@DATE) ORDER BY ID,TimeStamp;";
                case "ADDEVENTLOG":
                    return "INSERT INTO Log_Event(EventType,Severity,ActiveTime,Source,Comment) SELECT 2,0,@StartTime,@Source,@Comment WHERE @Comment<>COALESCE((SELECT Comment FROM Log_Event WHERE EventType=2 AND Source=@Source ORDER BY SQLCounter DESC LIMIT 1),'');";
                case "GETEVENTTIME":
                    return "SELECT E.ActiveTime,(SELECT N.ActiveTime FROM Log_Event N WHERE N.EventType=E.EventType AND N.Source=E.Source AND N.SQLCounter>E.SQLCounter ORDER BY N.SQLCounter LIMIT 1) FROM Log_Event E WHERE E.EventType=@EVENTTYPE AND E.Source=@SOURCE AND E.Comment=@COMMENT ORDER BY E.ActiveTime DESC LIMIT 1;";
                case "READALL":
                    return "SELECT COUNT(*) FROM Meta_Tag WHERE GroupID=@GroupID AND IsActive=1;SELECT TagID,DataType,COALESCE(DefaultValue,0) FROM Meta_Tag WHERE IsActive=1 AND GroupID=@GroupID ORDER BY TagID;";
                case "READVALUEBYID":
                    return "SELECT DefaultValue FROM Meta_Tag WHERE TagID=@ID;";
                case "UPDATEVALUEBYID":
                    return "UPDATE Meta_Tag SET DefaultValue=@Value WHERE TagID=@ID;";
                default:
                    throw new NotSupportedException("SQLite procedure not implemented: " + name);
            }
        }

        private DbDataReader Reader(string sql, DbParameter[] parameters)
        {
            var connection = Open();
            SQLiteCommand command = null;
            try
            {
                command = Command(connection, sql, parameters);
                return command.ExecuteReader(CommandBehavior.CloseConnection);
            }
            catch
            {
                if (command != null) command.Dispose();
                connection.Dispose();
                throw;
            }
        }

        public DbDataReader ExecuteReader(string sSQL)
        {
            return Reader(sSQL, null);
        }

        public DbDataReader ExecuteProcedureReader(string sSQL, params DbParameter[] ParaName)
        {
            return Reader(ProcedureSql(sSQL, ParaName), ParaName);
        }

        private DataSet Query(string sql, DbParameter[] parameters)
        {
            using (var connection = Open())
            using (var command = Command(connection, sql, parameters))
            using (var adapter = new SQLiteDataAdapter(command))
            {
                var ds = new DataSet();
                adapter.Fill(ds);
                return ds;
            }
        }

        public DataSet ExecuteDataset(string SQL) { return Query(SQL, null); }
        public DataSet ExecuteDataset(string SQL, string TableName)
        {
            var ds = ExecuteDataset(SQL);
            if (ds.Tables.Count > 0) ds.Tables[0].TableName = TableName;
            return ds;
        }

        public DataSet ExecuteDataset(string[] SQLs, string[] TableNames)
        {
            var ds = new DataSet();
            for (int i = 0; i < SQLs.Length; i++)
            {
                var table = ExecuteDataTable(SQLs[i]);
                table.TableName = TableNames[i];
                ds.Tables.Add(table);
            }
            return ds;
        }

        public void FillDataSet(ref DataSet ds, string SQL, string TableName)
        {
            var table = ExecuteDataTable(SQL);
            table.TableName = TableName;
            ds.Tables.Add(table);
        }

        public DataTable ExecuteDataTable(string SQL) { return ExecuteDataset(SQL).Tables[0].Copy(); }
        public DataSet ExecuteDataSetProcedure(string ProName, params DbParameter[] ParaName)
        {
            return Query(ProcedureSql(ProName, ParaName), ParaName);
        }

        public DataSet ExecuteDataSetProcedure(string ProName, ref int returnValue, params DbParameter[] ParaName)
        {
            var ds = ExecuteDataSetProcedure(ProName, ParaName);
            returnValue = 0;
            return ds;
        }

        public DataTable ExecuteDataTableProcedure(string ProName, params DbParameter[] ParaName)
        {
            return ExecuteDataSetProcedure(ProName, ParaName).Tables[0].Copy();
        }

        public DataTable ExecuteDataTableProcedure(string ProName, ref int returnValue, DbParameter[] ParaName)
        {
            var table = ExecuteDataTableProcedure(ProName, ParaName);
            returnValue = 0;
            return table;
        }

        public DataRow ExecuteDataRowProcedure(string ProName, params DbParameter[] ParaName)
        {
            var table = ExecuteDataTableProcedure(ProName, ParaName);
            return table.Rows.Count > 0 ? table.Rows[0] : table.NewRow();
        }

        public DataRowView ExecuteDataRowViewProcedure(string ProName, params DbParameter[] ParaName)
        {
            var table = ExecuteDataTableProcedure(ProName, ParaName);
            return table.Rows.Count > 0 ? table.DefaultView[0] : table.DefaultView.AddNew();
        }

        public object ExecuteScalar(string sSQL)
        {
            using (var connection = Open())
            using (var command = new SQLiteCommand(sSQL, connection))
                return command.ExecuteScalar();
        }

        public int ExecuteNonQuery(string SQL) { return ExecuteNonQuery(new[] { SQL }); }
        public int ExecuteNonQuery(string[] SQLs) { return ExecuteNonQuery(SQLs, null); }

        public int ExecuteNonQuery(string[] SQLs, object[][] Pars)
        {
            try
            {
                using (var connection = Open())
                using (var transaction = connection.BeginTransaction())
                using (var command = new SQLiteCommand(connection))
                {
                    command.Transaction = transaction;
                    int result = 0;
                    for (int i = 0; i < SQLs.Length; i++)
                    {
                        command.CommandText = SQLs[i];
                        command.Parameters.Clear();
                        if (Pars != null && Pars[i] != null)
                        {
                            for (int j = 0; j < Pars[i].Length; j++)
                                command.Parameters.AddWithValue("@p" + j, Pars[i][j] ?? DBNull.Value);
                        }
                        result = command.ExecuteNonQuery();
                    }
                    transaction.Commit();
                    return result;
                }
            }
            catch (Exception e)
            {
                CallException(e.Message);
                return -1;
            }
        }

        public bool ExecuteStoredProcedure(string ProName) { return ExecuteStoredProcedure(ProName, new DbParameter[0]) >= 0; }

        public int ExecuteStoredProcedure(string ProName, params DbParameter[] ParaName)
        {
            try
            {
                if (string.Equals(ProName, "GetEventTime", StringComparison.OrdinalIgnoreCase))
                {
                    var start = Parameter(ParaName, "@STARTTIME");
                    var end = Parameter(ParaName, "@ENDTIME");
                    start.Value = end.Value = DBNull.Value;
                    using (var reader = ExecuteProcedureReader(ProName, ParaName))
                    {
                        if (reader.Read())
                        {
                            if (!reader.IsDBNull(0)) start.Value = reader.GetDateTime(0);
                            if (!reader.IsDBNull(1)) end.Value = reader.GetDateTime(1);
                        }
                    }
                    return 0;
                }
                using (var connection = Open())
                using (var command = Command(connection, ProcedureSql(ProName, ParaName), ParaName))
                    command.ExecuteNonQuery();
                return 0;
            }
            catch (Exception e)
            {
                CallException(e.Message);
                return -1;
            }
        }

        private static string Quote(string name)
        {
            return "\"" + name.Replace("\"", "\"\"") + "\"";
        }

        private static void InsertRows(SQLiteConnection connection, SQLiteTransaction transaction, IDataReader reader, string tableName)
        {
            string[] names = new string[reader.FieldCount];
            string[] parameters = new string[reader.FieldCount];
            for (int i = 0; i < names.Length; i++)
            {
                names[i] = Quote(reader.GetName(i));
                parameters[i] = "@p" + i;
            }
            string sql = "INSERT INTO " + Quote(tableName) + "(" + string.Join(",", names) + ") VALUES (" + string.Join(",", parameters) + ")";
            using (var command = new SQLiteCommand(sql, connection, transaction))
            {
                for (int i = 0; i < parameters.Length; i++)
                    command.Parameters.AddWithValue(parameters[i], DBNull.Value);
                while (reader.Read())
                {
                    for (int i = 0; i < parameters.Length; i++)
                    {
                        object value = reader.GetValue(i);
                        var nullable = value as System.Data.SqlTypes.INullable;
                        if (nullable != null && nullable.IsNull) value = DBNull.Value;
                        command.Parameters[i].Value = value ?? DBNull.Value;
                    }
                    command.ExecuteNonQuery();
                }
            }
        }

        public bool BulkCopy(IDataReader reader, string tableName, string command = null, SqlBulkCopyOptions options = SqlBulkCopyOptions.Default)
        {
            try
            {
                using (var connection = Open())
                using (var transaction = connection.BeginTransaction())
                {
                    if (!string.IsNullOrEmpty(command))
                    {
                        using (var before = new SQLiteCommand(command, connection, transaction))
                            before.ExecuteNonQuery();
                    }
                    InsertRows(connection, transaction, reader, tableName);
                    transaction.Commit();
                    return true;
                }
            }
            catch (Exception e)
            {
                CallException(e.Message);
                return false;
            }
        }

        // TagConfig replaces all configuration tables at once; commit them together on SQLite.
        public bool SaveConfiguration(string sql, IDataReader tags, IDataReader conditions, IDataReader subconditions, IDataReader scales, IDataReader arguments)
        {
            try
            {
                using (var connection = Open())
                using (var transaction = connection.BeginTransaction())
                {
                    using (var command = new SQLiteCommand(sql + ";DELETE FROM Meta_Tag;DELETE FROM Meta_Condition;DELETE FROM Meta_SubCondition;DELETE FROM Meta_Scale;DELETE FROM Argument;", connection, transaction))
                        command.ExecuteNonQuery();
                    InsertRows(connection, transaction, tags, "Meta_Tag");
                    InsertRows(connection, transaction, conditions, "Meta_Condition");
                    InsertRows(connection, transaction, subconditions, "Meta_SubCondition");
                    InsertRows(connection, transaction, scales, "Meta_Scale");
                    InsertRows(connection, transaction, arguments, "Argument");
                    transaction.Commit();
                    return true;
                }
            }
            catch (Exception e)
            {
                CallException(e.Message);
                return false;
            }
        }
    }
}

using System.Runtime.InteropServices;
using System.Text;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace ClipFlow.Core;

// Windows ships SQLite as winsqlite3.dll. No third-party provider or network service is required.
public sealed class NativeSqlite : IDisposable
{
    private readonly DatabaseHandle _db;
    private const int Row = 100, Done = 101;
    private SearchFunction? _searchFunction;
    private string _searchQuery = "";
    public NativeSqlite(string path) : this(path, readOnly: false) { }

    internal NativeSqlite(string path, bool readOnly)
    {
        var result = sqlite3_open_v2(path, out _db, (readOnly ? 0x1 : 0x2 | 0x4) | 0x10000, IntPtr.Zero);
        if (result != 0 || sqlite3_busy_timeout(_db, 1000) != 0)
        {
            var message = _db.IsInvalid ? "SQLite could not open the database" : Error();
            Dispose();
            throw new IOException(message);
        }
    }
    private string Error()
    {
        // The returned message belongs to the connection until it is closed.
        lock (_db) return Marshal.PtrToStringUTF8(sqlite3_errmsg(_db)) ?? "SQLite error";
    }
    public void Execute(string sql, params object?[] values)
    {
        using var statement = Prepare(sql, values);
        var result = sqlite3_step(statement);
        if (result != Done && result != Row) throw new IOException(Error());
    }
    public List<object?[]> Query(string sql, params object?[] values) => ReadRows(sql, values).ToList();

    internal List<object?[]> QueryWithTextFunctions(string sql, params object?[] values)
    {
        EnsureTextFunctions();
        return Query(sql, values);
    }

    private void EnsureTextFunctions()
    {
        if (_searchFunction is not null) return;
        const int utf16 = 4;
        SearchFunction function = WriteSearchResult;
        if (sqlite3_create_function_v2(_db, "clipflow_search", 2, utf16, IntPtr.Zero, function,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != 0) throw new IOException(Error());
        _searchFunction = function;
    }

    internal List<object?[]> Search(string sql, string query, CancellationToken token, params object?[] values)
    {
        token.ThrowIfCancellationRequested();
        EnsureTextFunctions();

        _searchQuery = query;
        ProgressFunction progress = _ => token.IsCancellationRequested ? 1 : 0;
        sqlite3_progress_handler(_db, 32, progress, IntPtr.Zero);
        try
        {
            var rows = Query(sql, values);
            token.ThrowIfCancellationRequested();
            return rows;
        }
        catch (IOException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        finally
        {
            sqlite3_progress_handler(_db, 0, null, IntPtr.Zero);
            _searchQuery = "";
            GC.KeepAlive(progress);
        }
    }

    private unsafe void WriteSearchResult(IntPtr context, int count, IntPtr args)
    {
        try
        {
            var textValue = Marshal.ReadIntPtr(args);
            const int sqlNull = 5;
            if (sqlite3_value_type(textValue) == sqlNull) return;
            var mode = sqlite3_value_int(Marshal.ReadIntPtr(args, IntPtr.Size));
            var textPointer = sqlite3_value_text16(textValue);
            if (textPointer == IntPtr.Zero)
            {
                const int noMemory = 7;
                if (sqlite3_errcode(_db) == noMemory) sqlite3_result_error_nomem(context);
                return;
            }
            var byteCount = sqlite3_value_bytes16(textValue);
            if (mode == 3)
            {
                sqlite3_result_int64(context, byteCount / sizeof(char));
                return;
            }
            if (byteCount == 0)
            {
                if (mode == 2) sqlite3_result_text(context, "", 0, new IntPtr(-1));
                return;
            }
            // SQLite owns this buffer. Its contents are only valid during this callback.
            var text = new ReadOnlySpan<char>((void*)textPointer, byteCount / sizeof(char));
            string? result;
            if (mode == 1)
                result = ClipboardFormats.GetWebLink(text)?.OriginalString;
            else if (mode == 2)
                result = TextPages.PreviewAround(text, 0);
            else
            {
                var match = text.IndexOf(_searchQuery, StringComparison.OrdinalIgnoreCase);
                result = match < 0 ? null : TextPages.PreviewAround(text, match);
            }
            if (result is not null)
                sqlite3_result_text(context, result, Encoding.UTF8.GetByteCount(result), new IntPtr(-1));
        }
        catch (Exception)
        {
            // Never let a managed exception cross the SQLite callback boundary.
            sqlite3_result_error(context, "ClipFlow could not search the text", -1);
        }
    }

    internal IEnumerable<object?[]> ReadRows(string sql, object?[]? values = null, int? blobColumn = null)
    {
        using var statement = Prepare(sql, values ?? []);
        int result;
        while ((result = sqlite3_step(statement)) == Row)
        {
            var row = new object?[sqlite3_column_count(statement)];
            for (var i = 0; i < row.Length; i++)
                row[i] = sqlite3_column_type(statement, i) switch
                {
                    1 => sqlite3_column_int64(statement, i),
                    4 when i == blobColumn => ReadBlob(statement, i),
                    5 => null,
                    _ => Marshal.PtrToStringUTF8(sqlite3_column_text(statement, i), sqlite3_column_bytes(statement, i))
                };
            yield return row;
        }
        if (result != Done) throw new IOException(Error());
    }
    private static byte[] ReadBlob(Statement statement, int column)
    {
        var pointer = sqlite3_column_blob(statement, column);
        var bytes = new byte[sqlite3_column_bytes(statement, column)];
        if (bytes.Length > 0) Marshal.Copy(pointer, bytes, 0, bytes.Length);
        return bytes;
    }

    public long Scalar(string sql, params object?[] values) => Convert.ToInt64(Query(sql, values)[0][0]);
    public void Transaction(Action action)
    {
        Execute("BEGIN IMMEDIATE");
        try { action(); Execute("COMMIT"); }
        catch { try { Execute("ROLLBACK"); } catch { } throw; }
    }
    private Statement Prepare(string sql, object?[] values)
    {
        var status = sqlite3_prepare_v2(_db, sql, -1, out var statement, IntPtr.Zero);
        try
        {
            if (status != 0) throw new IOException(Error());
            if (statement.IsInvalid) throw new ArgumentException("SQL contains no statement.", nameof(sql));
            for (var i = 0; i < values.Length; i++)
            {
                var result = values[i] switch
                {
                    null => sqlite3_bind_null(statement, i + 1),
                    string text => sqlite3_bind_text(statement, i + 1, text, System.Text.Encoding.UTF8.GetByteCount(text), new IntPtr(-1)),
                    bool flag => sqlite3_bind_int64(statement, i + 1, flag ? 1 : 0),
                    _ => sqlite3_bind_int64(statement, i + 1, Convert.ToInt64(values[i]))
                };
                if (result != 0) throw new IOException(Error());
            }
            return statement;
        }
        catch { statement.Dispose(); throw; }
    }
    public void Dispose()
    {
        lock (_db) _db.Dispose();
    }

    private sealed class DatabaseHandle : SafeHandle
    {
        public DatabaseHandle() : base(IntPtr.Zero, ownsHandle: true) { }
        public override bool IsInvalid => handle == IntPtr.Zero;
        protected override bool ReleaseHandle() => sqlite3_close_v2(handle) == 0;
    }

    private sealed class Statement : SafeHandle
    {
        public Statement() : base(IntPtr.Zero, ownsHandle: true) { }
        public override bool IsInvalid => handle == IntPtr.Zero;
        protected override bool ReleaseHandle()
        {
            // The result can report a previous step error even though the statement was freed.
            sqlite3_finalize(handle);
            return true;
        }
    }

    // Fixed-argument exports in the Windows system SQLite library use stdcall on x86.
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SearchFunction(IntPtr context, int count, IntPtr args);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ProgressFunction(IntPtr state);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern int sqlite3_create_function_v2(DatabaseHandle db, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int argCount, int encoding, IntPtr application, SearchFunction function, IntPtr step, IntPtr final, IntPtr destroy);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern void sqlite3_progress_handler(DatabaseHandle db, int operations, ProgressFunction? progress, IntPtr state);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern IntPtr sqlite3_value_text16(IntPtr value);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern int sqlite3_value_bytes16(IntPtr value);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern int sqlite3_value_int(IntPtr value);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern int sqlite3_value_type(IntPtr value);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern int sqlite3_errcode(DatabaseHandle db);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern void sqlite3_result_int64(IntPtr context, long value);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern void sqlite3_result_text(IntPtr context, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int bytes, IntPtr destructor);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern void sqlite3_result_error(IntPtr context, [MarshalAs(UnmanagedType.LPUTF8Str)] string message, int bytes);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern void sqlite3_result_error_nomem(IntPtr context);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out DatabaseHandle db, int flags, IntPtr vfs);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern int sqlite3_close_v2(IntPtr db);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern IntPtr sqlite3_errmsg(DatabaseHandle db);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern int sqlite3_busy_timeout(DatabaseHandle db, int ms);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern int sqlite3_prepare_v2(DatabaseHandle db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out Statement statement, IntPtr tail);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern int sqlite3_step(Statement statement);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern int sqlite3_finalize(IntPtr statement);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern int sqlite3_bind_null(Statement statement, int index);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern int sqlite3_bind_int64(Statement statement, int index, long value);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern int sqlite3_bind_text(Statement statement, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int bytes, IntPtr destructor);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern int sqlite3_column_count(Statement statement);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern int sqlite3_column_type(Statement statement, int index);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern long sqlite3_column_int64(Statement statement, int index);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern IntPtr sqlite3_column_text(Statement statement, int index);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern IntPtr sqlite3_column_blob(Statement statement, int index);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] private static extern int sqlite3_column_bytes(Statement statement, int index);
}

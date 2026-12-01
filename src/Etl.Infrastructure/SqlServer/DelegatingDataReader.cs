using System.Collections;
using System.Data.Common;

namespace GuidewireSalesforceEtl.Infrastructure.SqlServer;

/// <summary>
/// Lightweight forward-only <see cref="DbDataReader"/> over an <see cref="IEnumerable{T}"/>
/// enabling zero-DataTable streaming ingestion into SQL Server via <c>SqlBulkCopy</c>.
/// </summary>
internal sealed class DelegatingDataReader<T> : DbDataReader
{
    private readonly IEnumerator<T> _enumerator;
    private readonly IReadOnlyList<(string ColumnName, Func<T, object?> Accessor)> _columns;
    private readonly Dictionary<string, int> _ordinals;
    private bool _isClosed;

    public DelegatingDataReader(
        IEnumerable<T> items,
        IReadOnlyList<(string ColumnName, Func<T, object?> Accessor)> columns)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(columns);

        _enumerator = items.GetEnumerator();
        _columns = columns;
        _ordinals = new Dictionary<string, int>(columns.Count, StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < columns.Count; i++)
        {
            _ordinals[columns[i].ColumnName] = i;
        }
    }

    public override int FieldCount => _columns.Count;

    public override bool HasRows => true;

    public override bool IsClosed => _isClosed;

    public override int RecordsAffected => -1;

    public override int Depth => 0;

    public override object this[int ordinal] => GetValue(ordinal);

    public override object this[string name] => GetValue(GetOrdinal(name));

    public override bool Read() => _enumerator.MoveNext();

    public override Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_enumerator.MoveNext());
    }

    public override object GetValue(int ordinal)
    {
        object? raw = _columns[ordinal].Accessor(_enumerator.Current);
        return raw ?? DBNull.Value;
    }

    public override bool IsDBNull(int ordinal) =>
        _columns[ordinal].Accessor(_enumerator.Current) is null;

    public override string GetName(int ordinal) => _columns[ordinal].ColumnName;

    public override int GetOrdinal(string name) =>
        _ordinals.TryGetValue(name, out int ordinal)
            ? ordinal
            : throw new IndexOutOfRangeException($"Unknown column '{name}'.");

    public override int GetValues(object[] values)
    {
        int count = Math.Min(values.Length, _columns.Count);
        for (int i = 0; i < count; i++)
        {
            values[i] = GetValue(i);
        }

        return count;
    }

    public override void Close()
    {
        if (!_isClosed)
        {
            _enumerator.Dispose();
            _isClosed = true;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Close();
        }

        base.Dispose(disposing);
    }

    public override bool NextResult() => false;

    public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;

    public override Type GetFieldType(int ordinal) => typeof(object);

    public override bool GetBoolean(int ordinal) => (bool)GetValue(ordinal);

    public override byte GetByte(int ordinal) => (byte)GetValue(ordinal);

    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) =>
        throw new NotSupportedException();

    public override char GetChar(int ordinal) => (char)GetValue(ordinal);

    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) =>
        throw new NotSupportedException();

    public override DateTime GetDateTime(int ordinal) => (DateTime)GetValue(ordinal);

    public override decimal GetDecimal(int ordinal) => (decimal)GetValue(ordinal);

    public override double GetDouble(int ordinal) => (double)GetValue(ordinal);

    public override float GetFloat(int ordinal) => (float)GetValue(ordinal);

    public override Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal);

    public override short GetInt16(int ordinal) => (short)GetValue(ordinal);

    public override int GetInt32(int ordinal) => (int)GetValue(ordinal);

    public override long GetInt64(int ordinal) => (long)GetValue(ordinal);

    public override string GetString(int ordinal) => (string)GetValue(ordinal);

    public override IEnumerator GetEnumerator() => throw new NotSupportedException();
}

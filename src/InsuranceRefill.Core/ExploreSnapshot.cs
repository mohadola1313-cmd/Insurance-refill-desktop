namespace InsuranceRefill.Core;

/// <summary>
/// In-memory Explore snapshot shared by Conclusion, Details and Card.
/// Rows are keyed by the stable PurchaseLineKey; merging the same key replaces
/// the cached value instead of creating duplicate rows.
/// </summary>
public sealed class ExploreSnapshot
{
    private readonly Dictionary<string, PurchaseLineView> _rows = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];

    public IReadOnlyList<PurchaseLineView> Rows =>
        _order.Where(_rows.ContainsKey).Select(key => _rows[key]).ToList();

    public int Count => _rows.Count;

    public void Replace(IEnumerable<PurchaseLineView> rows)
    {
        _rows.Clear();
        _order.Clear();
        Merge(rows);
    }

    public void Merge(IEnumerable<PurchaseLineView> rows)
    {
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.PurchaseLineKey))
                throw new ArgumentException("Snapshot rows require a PurchaseLineKey.", nameof(rows));
            if (!_rows.ContainsKey(row.PurchaseLineKey))
                _order.Add(row.PurchaseLineKey);
            _rows[row.PurchaseLineKey] = row;
        }
    }

    public IReadOnlyList<PurchaseLineView> GetInvoiceLines(string invoiceKey) =>
        Rows.Where(row => string.Equals(row.InvoiceKey, invoiceKey, StringComparison.Ordinal)).ToList();

    public void UpdateFollowUp(string invoiceKey, string action, string notes) =>
        UpdateInvoice(invoiceKey, row => row with { Action = action, Notes = notes });

    public void UpdateInvoiceStatus(string invoiceKey, string status) =>
        UpdateInvoice(invoiceKey, row => row with { ModifiedStatus = status });

    public void UpdateInvoiceDueDate(string invoiceKey, string? dueDate) =>
        UpdateInvoice(invoiceKey, row => row with { InvoiceModifiedDueDate = dueDate });

    public void ResetInvoiceOverrides(string invoiceKey) =>
        UpdateInvoice(invoiceKey, row => row with
        {
            ModifiedStatus = null,
            ModifiedDueDate = null,
            InvoiceModifiedDueDate = null
        });

    public bool UpdateLineStatus(string lineKey, string status) =>
        UpdateLine(lineKey, row => row with { ModifiedStatus = status });

    public bool UpdateLineDueDate(string lineKey, string? dueDate) =>
        UpdateLine(lineKey, row => row with { ModifiedDueDate = dueDate });

    public bool ResetLineStatus(string lineKey) =>
        UpdateLine(lineKey, row => row with { ModifiedStatus = null });

    public bool ResetLineDueDate(string lineKey) =>
        UpdateLine(lineKey, row => row with { ModifiedDueDate = null });

    private void UpdateInvoice(string invoiceKey, Func<PurchaseLineView, PurchaseLineView> update)
    {
        foreach (var key in _order.ToList())
            if (_rows.TryGetValue(key, out var row) && row.InvoiceKey == invoiceKey)
                _rows[key] = update(row);
    }

    private bool UpdateLine(string lineKey, Func<PurchaseLineView, PurchaseLineView> update)
    {
        if (!_rows.TryGetValue(lineKey, out var row))
            return false;
        _rows[lineKey] = update(row);
        return true;
    }
}

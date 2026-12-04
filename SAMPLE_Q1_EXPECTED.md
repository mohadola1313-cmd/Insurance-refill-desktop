# Q1 sample inspection

Source: `q1 test.xlsx`

Observed schema:
- Worksheet: `Sheet2`
- Columns: 51
- Data rows: 5
- Header row contains the required transaction fields.
- `Trx Time` is an Excel date/time cell whose date component is the 1900 Excel epoch; the parser outputs only `HH:mm:ss`.
- `Code` and related identifiers are handled as text.
- The sample includes multiple lines for a receipt, so one row is not assumed to equal one invoice.

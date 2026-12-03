namespace InsuranceRefill.Core;

public sealed record IncomingSaleRow(
    string ReceiptNumber,
    string Branch,
    string TrxMonth,
    string TrxDate,
    string TrxTime,
    string LoyaltyName,
    string LoyaltyPhone,
    string ItemCode,
    string Description,
    decimal Quantity,
    decimal PreNetValue,
    string MembershipId,
    string SourceFile,
    string NphiesPayerCode = "");

public sealed record RejectedCode(string Code, string Description, int RowCount, string Reason);

public sealed record ImportValidationResult(
    IReadOnlyList<IncomingSaleRow> AcceptedRows,
    IReadOnlyList<RejectedCode> RejectedCodes,
    int AcceptedMasterRows,
    int AcceptedMilkRows);

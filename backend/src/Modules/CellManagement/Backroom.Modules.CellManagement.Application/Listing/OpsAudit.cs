using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Backroom.Modules.CellManagement.Application.Listing;

/// <summary>
/// The audit event of an operations call: account id when known, action, result and trace id; no personal
/// data. It is a structured log event until the audit log exists.
/// </summary>
internal sealed partial class OpsAudit(ILogger<OpsAudit> logger)
{
    public const string Success = "success";

    public const string Invalid = "invalid";

    public const string Rejected = "rejected";

    public const string Cancelled = "cancelled";

    public const string Failed = "failed";

    public const string Unauthenticated = "denied.unauthenticated";

    public const string Forbidden = "denied.forbidden";

    /// <summary>Records a change of an organization's plan limits: the organization and the new values are not personal data.</summary>
    public void RecordLimits(Guid? accountId, string action, string result, Guid organizationId, int? visibleHistoryDays, long? fileQuotaBytes)
    {
        var account = accountId?.ToString() ?? "unknown";
        var trace = Activity.Current?.TraceId.ToString() ?? "none";
        LogLimitsAudit(logger, account, action, organizationId, visibleHistoryDays, fileQuotaBytes, result, trace);
    }

    /// <summary>Records the event; <paramref name="cellId"/> names the cell the call acted on, when it has one.</summary>
    public void Record(Guid? accountId, string action, string result, string? cellId = null)
    {
        var account = accountId?.ToString() ?? "unknown";
        var trace = Activity.Current?.TraceId.ToString() ?? "none";
        if (cellId is null)
        {
            LogAudit(logger, account, action, result, trace);
        }
        else
        {
            LogCellAudit(logger, account, action, cellId, result, trace);
        }
    }

    [LoggerMessage(EventId = 20, Level = LogLevel.Information, Message = "Audit: account {AccountId} {Action} {Result} (trace {TraceId}).")]
    private static partial void LogAudit(ILogger logger, string accountId, string action, string result, string traceId);

    [LoggerMessage(EventId = 22, Level = LogLevel.Information, Message = "Audit: account {AccountId} {Action} organization {OrganizationId} history days {VisibleHistoryDays} quota bytes {FileQuotaBytes} {Result} (trace {TraceId}).")]
    private static partial void LogLimitsAudit(ILogger logger, string accountId, string action, Guid organizationId, int? visibleHistoryDays, long? fileQuotaBytes, string result, string traceId);

    [LoggerMessage(EventId = 21, Level = LogLevel.Information, Message = "Audit: account {AccountId} {Action} cell {CellId} {Result} (trace {TraceId}).")]
    private static partial void LogCellAudit(ILogger logger, string accountId, string action, string cellId, string result, string traceId);
}

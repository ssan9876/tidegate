// Messages exchanged between the server and both consoles. The desktop app compiles this file directly.
namespace Tidegate.Contracts;

public record LoginRequest(string Password);
public record LoginResponse(string Token, bool MustChangePassword);
public record PasswordChange(string Current, string New);

public record Overview(int Updates, int Undecided, int Approved, int Declined, int Products, int Classifications,
    bool MustChangePassword, SyncRun? LastSync, SyncStatus Sync, List<UpdateRow> NeedsReview);

public record UpdateRow(string Id, int Revision, string Title, string? Kb, string? Severity, string Classification,
    string Created, long Size, string State, bool Superseded);
public record UpdatePage(int Total, int Page, int PageSize, List<UpdateRow> Items);
public record UpdateFile(string Name, long Size, string? Url);
public record GroupDecision(long GroupId, string GroupName, bool Approved);
public record UpdateDetail(UpdateRow Update, string? Description, string? MoreInfoUrl, List<string> Products,
    List<UpdateFile> Files, List<string> SupersededBy, List<GroupDecision> Groups, List<StatusCount> Computers, List<NotOffered> NotOffered);
/// <summary>Computers that an update is approved for but that are not getting it. Only the first few are named.</summary>
public record NotOffered(string Reason, int Count, List<string> Computers);
public record StatusCount(string Status, int Count);

/// <summary>Action is one of: approve, unapprove, decline, restore. GroupId is required for the first two.</summary>
public record DecisionRequest(List<string> Ids, string Action, long? GroupId);
public record Changed(int Count);

public record Category(string Id, string Title, string Type, string? ParentId, string? ParentTitle, bool Selected);
public record ScopeRequest(List<string> Ids);
public record Group(long Id, string Name, bool BuiltIn, int Approvals, int Computers);
public record NewGroup(string Name);

/// <summary>Counts are of updates: needed (not installed yet), installed, and failed.</summary>
public record Computer(string Id, string Name, long GroupId, string GroupName, string? Os, string? Model, string LastSeen, string? LastScan, string? LastError,
    int Needed, int Installed, int Failed);
public record MoveRequest(List<string> Ids, long GroupId);

public record SyncRun(long Id, string Started, string? Finished, string Result, int Added, string? Message);
public record SyncStatus(bool Running, string Stage, int Done, int Total);
public record SyncView(SyncStatus Status, List<SyncRun> History, int? DailyHourUtc);
public record ScheduleRequest(int? DailyHourUtc);
public record ApiError(string Error);

using System.Text.Json;
using System.Text.Json.Serialization;

static class AutomationConstants
{
    public const int SchemaVersion = 1;
    public const int CompilerVersion = 2;
    public const int MaxBatchMessages = 20;
    public const int MaxExcerptBytes = 2048;
    public const int InferenceTimeoutSeconds = 30;
    public const int LeaseSeconds = 120;
    public const int MaxMovesPerRun = 25;
    public const int MaxMovesPerDay = 100;
    public const int MaxPreviewMessages = 10;
    public const int MaxBriefingMessages = 30;
    public const int MaxPredicateDepth = 3;
    public const int MaxPlanRules = 50;
    public const int MaxDocumentLength = 16000;
    public const int RunRetentionDays = 30;

    public static readonly HashSet<string> AllowedLabels = new(StringComparer.Ordinal)
    {
        "adPromotion",
        "spamCandidate",
        "workEnquiry",
        "githubCommentOrUpstreamUpdate",
        "unreadWorkSummary"
    };

    public static readonly HashSet<string> AllowedTriggers = new(StringComparer.Ordinal)
    {
        "mail.received",
        "scheduler.tick"
    };

    public static readonly HashSet<string> AllowedFrequencies = new(StringComparer.Ordinal)
    {
        "daily",
        "weekdays"
    };

    public static readonly HashSet<string> AllowedScopes = new(StringComparer.Ordinal)
    {
        "approvedInboxes",
        "selectedAccounts"
    };

    public static readonly HashSet<string> AllowedTargetKinds = new(StringComparer.Ordinal)
    {
        "customFolder",
        "deliveryYearFolder",
        "verifiedTrash"
    };

    public static readonly JsonSerializerOptions StrictJson = new()
    {
        PropertyNameCaseInsensitive = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

// Strict plan schema (deserialized with UnmappedMemberHandling.Disallow)
sealed record AutomationPlan(
    int Version,
    AutomationRule[] Rules
);

sealed record AutomationRule(
    string Id,
    int Line,
    string Trigger,
    AutomationScheduleSpec? Schedule,
    string Scope,
    string[]? AccountIds,
    AutomationMatch Match,
    AutomationAction[] Actions
);

sealed record AutomationScheduleSpec(
    string Frequency,
    string LocalTime
);

sealed record AutomationMatch(
    AutomationMatch[]? All = null,
    AutomationMatch[]? Any = null,
    AutomationMatch? Not = null,
    string? Domain = null,
    string? Sender = null,
    string? SubjectContains = null,
    string? Folder = null,
    int? OlderThanCalendarYears = null,
    bool? Unread = null,
    bool? Flagged = null,
    string? Label = null,
    string[]? ConfirmedDomains = null,
    string[]? UpstreamHints = null,
    string? Organization = null
);

sealed record AutomationAction(
    string Kind,
    bool? Value = null,
    string? TargetKind = null,
    string? FolderName = null,
    string? Title = null
);

// Permission grants bound to a validated revision
sealed record AutomationGrants(
    bool AllowFlag = false,
    bool AllowCreateFolders = false,
    string[]? AllowedTargetFolders = null,
    bool AllowTrash = false,
    bool SpamPolicyCalibrated = false,
    string[]? ApprovedAccountIds = null,
    string? DataExposure = null
);

sealed record AutomationError(
    int Line,
    string Code,
    string Message,
    string? Suggestion = null
);

sealed record AutomationRuleInterpretation(
    string RuleId,
    int Line,
    string Summary,
    string Trigger,
    string Scope,
    string? NextLocalRun,
    string[] Folders,
    string[] Writes,
    string? Clarification
);

sealed record AutomationStateRecord(
    bool Enabled,
    long Generation,
    string? DraftRevision,
    string? ActiveRevision,
    string Timezone,
    long? NextWake,
    long Updated
);

sealed record AutomationRevisionRecord(
    string Id,
    int Version,
    string Text,
    string InputHash,
    string? ConnectionId,
    string? FamilyId,
    string? Effort,
    string Timezone,
    string[] ScopeAccountIds,
    AutomationGrants Grants,
    int SchemaVersion,
    int CompilerVersion,
    AutomationPlan? Plan,
    string Status,
    AutomationError[] Errors,
    AutomationRuleInterpretation[] Summaries,
    long Created,
    long Updated
);

sealed record AutomationCursorRecord(
    string Account,
    string Source,
    string Folder,
    uint Epoch,
    uint HighWater,
    string[] KnownIds,
    long ActivatedAt,
    long CompletedAt
);

sealed record AutomationScheduleRecord(
    string RevisionId,
    string RuleId,
    string Frequency,
    string LocalTime,
    string Timezone,
    long NextUtc,
    string? LastOccurrence
);

sealed record AutomationJobRecord(
    string Id,
    string EventKey,
    string RevisionId,
    long Generation,
    string Kind,
    string Origin,
    int Depth,
    string? Account,
    string? RuleId,
    string PayloadJson,
    long DueAt,
    long? LeaseUntil,
    int Attempts,
    string State,
    string? ContinuationJson,
    string? ResultJson,
    string? Error,
    long Created,
    long Updated
);

sealed record AutomationEffectRecord(
    string Id,
    string OpKey,
    string JobId,
    string RevisionId,
    string RuleId,
    string Account,
    string SourceFolder,
    string SourceId,
    string ActionKind,
    string? TargetFolder,
    string? DestId,
    string Status,
    string? Error,
    long Created,
    long Updated
);

// Activity reports (server-owned link targets)
sealed record ActivityLink(
    string Label,
    string Account,
    string MessageId,
    string? Folder = null,
    string? FallbackQuery = null
);

sealed record ActivityItem(
    string Id,
    string Kind,
    string Subject,
    string Preview,
    long Created,
    bool Unread,
    bool Flagged,
    int LinkCount
);

sealed record ActivityDetail(
    string Id,
    string Kind,
    string Subject,
    string Preview,
    string Body,
    ActivityLink[] Links,
    long Created,
    bool Unread,
    bool Flagged
);

// Strict classifier output schema
sealed record ClassifierResponse(
    ClassifierItem[] Results
);

sealed record ClassifierItem(
    string Id,
    string[] Labels,
    string Confidence,
    string? Reason = null
);

// Preview result DTOs
sealed record PreviewItem(
    string Account,
    string MessageId,
    string Folder,
    string Subject,
    string From,
    string ProposedAction,
    string Reason,
    string? RuleId = null
);

sealed record PreviewResult(
    bool Empty,
    int Sampled,
    PreviewItem[] Items,
    string[] Warnings,
    int EstimatedArchiveBacklog = 0,
    string[]? ArchiveTargets = null
);

// Request DTOs
sealed record SaveRulesRequest(
    int? ExpectedVersion,
    string Text,
    string? ConnectionId,
    string? FamilyId,
    string? Effort,
    string? Timezone,
    string[]? AccountIds
);

sealed record PreviewRequest(
    string RevisionId,
    string[]? SelectedMessageIds = null,
    bool AcceptDataExposure = false
);

sealed record ActivateRulesRequest(
    string RevisionId,
    int? ExpectedActiveVersion,
    bool AllowFlag = false,
    bool AllowCreateFolders = false,
    bool AllowTrash = false,
    bool AcceptDataExposure = false,
    string[]? ApprovedAccountIds = null,
    string[]? AllowedTargetFolders = null
);

sealed record PatchActivityRequest(
    bool? Unread,
    bool? Flagged
);

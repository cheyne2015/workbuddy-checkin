using System.Globalization;
using System.Text.Json.Serialization;

namespace WorkBuddyAutoClaim;

internal sealed record RunStatus
{
    public DateTimeOffset UpdatedAt { get; init; }
    public string Mode { get; init; } = "Automatic";
    public string Outcome { get; init; } = "None";
    public string Message { get; init; } = "暂无领取记录";
    public string? BeforeBalance { get; init; }
    public string? AfterBalance { get; init; }
    public int AttemptsPerformed { get; init; }
    public int MaxAttempts { get; init; }
    public string? ExecutionChannel { get; init; }
    public string? ApiResult { get; init; }
    public string? CreditGained { get; init; }
    public int? StreakDays { get; init; }
    public string? CurrentBalance { get; init; }
    public CreditsValueSource? CurrentBalanceSource { get; init; }
    public DateTimeOffset? CurrentBalanceUpdatedAt { get; init; }
    public string? CheckInCreditsTotal { get; init; }
    public int? ActivityCreditsRecordedTotal { get; init; }
    // Legacy fields retained so existing run-status.json files remain readable.
    public string? TotalCredits { get; init; }
    public CreditsValueSource? TotalCreditsSource { get; init; }
    public DateTimeOffset? TotalCreditsUpdatedAt { get; init; }
    public string? EndpointHost { get; init; }
    public string? FallbackReason { get; init; }
    public bool BalanceFresh { get; init; } = true;
    public string? PendingEndpointHost { get; init; }
    public string? GrowthMessage { get; init; }
    public DateTimeOffset? GrowthUpdatedAt { get; init; }
    public int GrowthCreditsGained { get; init; }
    public int? LastGrowthRewardCredits { get; init; }
    public DateTimeOffset? LastGrowthRewardAt { get; init; }
    public int? GrowthEnergy { get; init; }
    public int? GrowthStreakDays { get; init; }
    public bool GrowthNeedsAttention { get; init; }
    public Dictionary<string, string>? GrowthModules { get; init; }
    public string? RouteDiscoveryMessage { get; init; }
    public DateTimeOffset? RouteDiscoveryUpdatedAt { get; init; }
    public string? UpdateMessage { get; init; }
    public DateTimeOffset? UpdateCheckedAt { get; init; }
    public string? AvailableVersion { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
internal enum CreditsValueSource
{
    Api,
    ApiWithGrowth,
    Ocr,
    CachedApi,
    CachedOcr,
    Cached
}

internal static class RunStatusBalance
{
    internal static string? Resolve(RunStatus? status)
    {
        if (status is null) return null;
        if (!string.IsNullOrWhiteSpace(status.CurrentBalance)) return status.CurrentBalance;
        if (status.TotalCreditsSource is (CreditsValueSource.Ocr or CreditsValueSource.CachedOcr) &&
            !string.IsNullOrWhiteSpace(status.TotalCredits)) return status.TotalCredits;
        if (status.ExecutionChannel is "Ocr" or "OcrFallback" or null)
            return status.AfterBalance ?? status.BeforeBalance;
        return null;
    }
}

internal static class RunStatusCheckInCredits
{
    internal static string? Resolve(RunStatus? status)
    {
        if (status is null) return null;
        if (!string.IsNullOrWhiteSpace(status.CheckInCreditsTotal)) return status.CheckInCreditsTotal;
        return status.TotalCreditsSource is (CreditsValueSource.Api or CreditsValueSource.ApiWithGrowth or
            CreditsValueSource.CachedApi) && !string.IsNullOrWhiteSpace(status.TotalCredits)
            ? status.TotalCredits
            : null;
    }
}

internal sealed record GrowthModuleDefinition(string Key, string Title);

internal static class GrowthModuleCatalog
{
    internal const string Travel = "travel";
    internal const string Tasks = "tasks";
    internal const string Makeup = "makeup";
    internal const string Redeem = "redeem";
    internal const string Lottery = "lottery";
    internal const string Buddy = "buddy";
    internal const string Summary = "summary";

    internal static readonly IReadOnlyList<GrowthModuleDefinition> Visible =
    [
        new(Travel, "旅行礼物"),
        new(Tasks, "任务"),
        new(Makeup, "补登"),
        new(Redeem, "连登奖励"),
        new(Lottery, "抽奖"),
        new(Buddy, "Buddy 盲盒")
    ];
}

internal sealed record DashboardStatusView(string Title, string Balance, string Detail, string UpdatedAt)
{
    internal static DashboardStatusView From(RunStatus? status)
    {
        if (status is null)
            return new DashboardStatusView("暂无领取记录", "--", "守护程序正在等待首次执行。", "--");

        var balance = RunStatusBalance.Resolve(status) ?? "未读取到";
        var title = status.Outcome switch
        {
            "Claimed" => "领取成功",
            "AlreadyClaimed" => "今日已领取",
            "Running" => "正在领取",
            "Queued" => "等待重试",
            "Pending" => "领取结果待确认",
            _ => "领取失败"
        };
        var balanceDetail = status.Outcome == "Claimed" && status.BalanceFresh &&
                            !string.IsNullOrWhiteSpace(status.BeforeBalance) &&
                            !string.IsNullOrWhiteSpace(status.AfterBalance)
            ? $"{status.BeforeBalance} → {status.AfterBalance}"
            : $"当前余额：{balance}{(status.BalanceFresh ? "" : "（接口领取后未刷新）")}";
        var attempts = status.MaxAttempts > 0
            ? $"尝试 {status.AttemptsPerformed}/{status.MaxAttempts}"
            : "尚未尝试";
        var mode = status.Mode == "Manual" ? "手动重试" : "每日自动领取";
        var channel = status.ExecutionChannel switch
        {
            "Api" => "接口快速通道",
            "OcrFallback" => "OCR 保底通道",
            _ => "传统 OCR 通道"
        };
        var reward = string.IsNullOrWhiteSpace(status.CreditGained) ? "" : $" · 本次 +{status.CreditGained}";
        var streak = status.StreakDays.HasValue ? $" · 连签 {status.StreakDays} 天" : "";
        var fallback = string.IsNullOrWhiteSpace(status.FallbackReason) ? "" : $" · 接口回退：{status.FallbackReason}";
        var latestGrowthRewardCredits = status.LastGrowthRewardCredits ??
                                        (status.GrowthCreditsGained > 0 ? status.GrowthCreditsGained : null);
        var latestGrowthRewardAt = status.LastGrowthRewardAt ??
                                   (status.GrowthCreditsGained > 0 ? status.GrowthUpdatedAt : null);
        var growth = status.GrowthUpdatedAt.HasValue
            ? status.GrowthCreditsGained > 0
                ? $"\n成长中心：本轮 +{status.GrowthCreditsGained} 积分 · 最近轮询 {status.GrowthUpdatedAt.Value.LocalDateTime:MM-dd HH:mm}" +
                  (status.GrowthNeedsAttention ? " · 需要处理" : "")
                : latestGrowthRewardCredits.HasValue && latestGrowthRewardAt.HasValue
                    ? $"\n成长中心：最近一次 +{latestGrowthRewardCredits.Value} 积分 · {latestGrowthRewardAt.Value.LocalDateTime:MM-dd HH:mm}" +
                      $" · 最近轮询 {status.GrowthUpdatedAt.Value.LocalDateTime:MM-dd HH:mm}" +
                      (status.GrowthNeedsAttention ? " · 需要处理" : "")
                    : $"\n成长中心：本轮 +0 积分 · 最近轮询 {status.GrowthUpdatedAt.Value.LocalDateTime:MM-dd HH:mm}" +
                      (status.GrowthNeedsAttention ? " · 需要处理" : "")
            : "";
        var route = string.IsNullOrWhiteSpace(status.RouteDiscoveryMessage) ? "" :
            $"\n接口路由（{status.RouteDiscoveryUpdatedAt?.LocalDateTime:MM-dd HH:mm}）：{status.RouteDiscoveryMessage}";
        var update = string.IsNullOrWhiteSpace(status.UpdateMessage) ? "" :
            $"\n程序更新（{status.UpdateCheckedAt?.LocalDateTime:MM-dd HH:mm}）：{status.UpdateMessage}";
        return new DashboardStatusView(title, balance,
            $"{balanceDetail}{reward}{streak} · {attempts}{fallback}\n{mode} · {channel}：{status.Message}{growth}{route}{update}",
            status.UpdatedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"));
    }
}

internal sealed record GrowthModuleView(string Key, string Title, string Detail);

internal sealed record GrowthCenterDashboardView(
    string CurrentBalance,
    string CurrentBalanceSource,
    string CheckInCreditsTotal,
    string ActivityCreditsRecordedTotal,
    string ActivityCreditsThisRun,
    string LatestReward,
    string LatestRewardAt,
    string StreakDays,
    string Energy,
    string UpdatedAt,
    string Summary,
    IReadOnlyList<GrowthModuleView> Modules,
    bool NeedsAttention)
{
    internal static GrowthCenterDashboardView From(RunStatus? status)
    {
        if (status is null)
            return Empty("等待首次执行");

        var rawBalance = RunStatusBalance.Resolve(status);
        var balance = FormatCredits(rawBalance);
        var source = status.CurrentBalanceSource switch
        {
            CreditsValueSource.Api => "余额接口实时",
            CreditsValueSource.ApiWithGrowth => "余额接口实时",
            CreditsValueSource.Ocr => "OCR 读取",
            CreditsValueSource.CachedApi => "最近余额接口记录",
            CreditsValueSource.CachedOcr => "最近 OCR 记录",
            CreditsValueSource.Cached => "最近缓存",
            _ when !string.IsNullOrWhiteSpace(status.CurrentBalance) => "已记录",
            _ when !string.IsNullOrWhiteSpace(rawBalance) && status.BalanceFresh => "OCR 读取",
            _ when !string.IsNullOrWhiteSpace(rawBalance) => "最近缓存",
            _ => "尚未读取"
        };
        if (status.CurrentBalanceUpdatedAt.HasValue)
            source += $"\n{status.CurrentBalanceUpdatedAt.Value.LocalDateTime:MM-dd HH:mm}";
        var modules = GrowthModuleCatalog.Visible.Select(module => new GrowthModuleView(
            module.Key,
            module.Title,
            status.GrowthModules?.TryGetValue(module.Key, out var detail) == true && !string.IsNullOrWhiteSpace(detail)
                ? detail
                : "暂无记录")).ToArray();
        var streak = status.StreakDays ?? status.GrowthStreakDays;
        var latestRewardCredits = status.LastGrowthRewardCredits ??
                                  (status.GrowthCreditsGained > 0 ? status.GrowthCreditsGained : null);
        var latestRewardAt = status.LastGrowthRewardAt ??
                             (status.GrowthCreditsGained > 0 ? status.GrowthUpdatedAt : null);
        return new GrowthCenterDashboardView(
            balance,
            source,
            FormatCredits(RunStatusCheckInCredits.Resolve(status)),
            status.ActivityCreditsRecordedTotal?.ToString(CultureInfo.InvariantCulture) ?? "尚未开始统计",
            $"+{status.GrowthCreditsGained}",
            latestRewardCredits.HasValue ? $"+{latestRewardCredits.Value}" : "--",
            latestRewardAt?.LocalDateTime.ToString("MM-dd HH:mm") ?? "尚无记录",
            streak.HasValue ? $"{streak.Value} 天" : "--",
            status.GrowthEnergy?.ToString(CultureInfo.InvariantCulture) ?? "--",
            status.GrowthUpdatedAt?.LocalDateTime.ToString("MM-dd HH:mm") ?? "--",
            !status.GrowthUpdatedAt.HasValue
                ? "暂无成长中心执行记录"
                : status.GrowthNeedsAttention
                    ? "部分项目需要处理，请查看下方明细。"
                    : status.GrowthCreditsGained > 0
                        ? $"本轮已完成，共获得 {status.GrowthCreditsGained} 积分。"
                        : "最近轮询完成，本轮暂无新增积分；最近一次成功领取记录已保留。",
            modules,
            status.GrowthNeedsAttention);
    }

    private static GrowthCenterDashboardView Empty(string summary) =>
        new("--", "尚未读取", "--", "尚未开始统计", "+0", "--", "尚无记录", "--", "--", "--", summary,
            GrowthModuleCatalog.Visible.Select(module => new GrowthModuleView(module.Key, module.Title, "暂无记录")).ToArray(), false);

    private static string FormatCredits(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "--";
        return decimal.TryParse(value.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed.ToString("#,0.##", CultureInfo.InvariantCulture)
            : value;
    }
}

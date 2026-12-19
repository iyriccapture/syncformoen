namespace SyncForMoen.Core;

/// <summary>診次。整個軟體（名單、紀錄）共用同一條時間線：早診、午診、晚診。</summary>
public enum ClinicSession { Morning, Afternoon, Evening }

public static class ClinicSessions
{
    /// <summary>午診從 13:00 開始，晚診從 18:00 開始。</summary>
    public static readonly TimeOnly AfternoonStarts = new(13, 0);
    public static readonly TimeOnly EveningStarts = new(18, 0);

    public static ClinicSession Of(TimeOnly t) =>
        t < AfternoonStarts ? ClinicSession.Morning : t < EveningStarts ? ClinicSession.Afternoon : ClinicSession.Evening;

    public static ClinicSession Of(DateTimeOffset at) => Of(TimeOnly.FromDateTime(at.ToLocalTime().DateTime));

    public static string Text(this ClinicSession s) => s switch
    {
        ClinicSession.Morning => "早診",
        ClinicSession.Afternoon => "午診",
        _ => "晚診",
    };
}

using ServerSync.Core.Models;
using ServerSync.Core.Observability;

namespace ServerSync.App.ViewModels;

/// <summary>
/// XAML 无法直接写枚举成员作为 CommandParameter（需 x:Static 且类型可访问），
/// 此处提供静态常量供绑定使用。
/// </summary>
public static class HaltResolutions
{
    public static HaltResolution Confirm => HaltResolution.ConfirmDeletion;

    public static HaltResolution Undo => HaltResolution.UndoDeletion;

    public static HaltResolution Recreate => HaltResolution.RecreateSession;
}

public static class ConflictChoices
{
    public static ConflictResolution KeepLocal => ConflictResolution.KeepLocal;

    public static ConflictResolution KeepRemote => ConflictResolution.KeepRemote;

    public static ConflictResolution KeepBoth => ConflictResolution.KeepBoth;

    public static ConflictResolution Skip => ConflictResolution.Skip;
}

/// <summary>供 ComboBox 绑定的枚举值列表。</summary>
public static class EnumSources
{
    public static IReadOnlyList<WorkMode> WorkModes { get; } =
        [WorkMode.Realtime, WorkMode.Manual, WorkMode.Mirror];

    public static IReadOnlyList<ArchiveFormat> ArchiveFormats { get; } =
        [ArchiveFormat.Auto, ArchiveFormat.TarGz, ArchiveFormat.TarZst,
         ArchiveFormat.Zip, ArchiveFormat.SevenZip];

    public static IReadOnlyList<ConflictResolution> Resolutions { get; } =
    [
        ConflictResolution.Unresolved,
        ConflictResolution.KeepLocal,
        ConflictResolution.KeepRemote,
        ConflictResolution.KeepBoth,
        ConflictResolution.Skip,
    ];
}

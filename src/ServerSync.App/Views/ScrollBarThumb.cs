using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace ServerSync.App.Views;

/// <summary>
/// 滚动条滑块。Track 负责尺寸和拖动，本类只避免 Thumb 的布局裁剪截掉模板下半段。
/// </summary>
public sealed class ScrollBarThumb : Thumb
{
    protected override Geometry GetLayoutClip(Size layoutSlotSize) => null!;
}

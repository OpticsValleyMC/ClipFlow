using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;

namespace ClipFlow.Views;

internal static class RecordingIcon
{
    private const string PausePath = "M6,3 A0.65,0.65 0 0 1 6.65,3.65 L6.65,16.35 A0.65,0.65 0 0 1 5.35,16.35 L5.35,3.65 A0.65,0.65 0 0 1 6,3 Z M14,3 A0.65,0.65 0 0 1 14.65,3.65 L14.65,16.35 A0.65,0.65 0 0 1 13.35,16.35 L13.35,3.65 A0.65,0.65 0 0 1 14,3 Z";
    private const string ResumePath = "F0 M2.75,2 L13.25,8 L2.75,14 Z M4,4.15 L10.7,8 L4,11.85 Z";

    internal static IconElement Create(bool recording) => recording
        ? CreatePath(PausePath)
        : new FontIcon { Glyph = "\uE768" };

    internal static PathIcon CreateForHeader(bool recording)
    {
        var icon = CreatePath(recording ? PausePath : ResumePath);
        icon.Width = icon.Height = 16;
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        // The tray's pause path is centered at (10, 10). Fit its center to the header's 16-DIP icon box.
        if (recording) icon.Data.Transform = new TranslateTransform { X = -2, Y = -2 };
        return icon;
    }

    private static PathIcon CreatePath(string data) => (PathIcon)XamlReader.Load(
        $"<PathIcon xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Data='{data}'/>");
}

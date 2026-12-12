using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ClipFlow.Views;

internal static class RecordingIcon
{
    private const string PauseTemplate = "PauseRecordingIconTemplate";
    private const string ResumeHeaderTemplate = "ResumeRecordingHeaderIconTemplate";

    internal static IconElement Create(bool recording) => recording
        ? CreatePath(PauseTemplate)
        : new FontIcon { Glyph = "\uE768" };

    internal static PathIcon CreateForHeader(bool recording)
    {
        var icon = CreatePath(recording ? PauseTemplate : ResumeHeaderTemplate);
        icon.Width = icon.Height = 16;
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        // The tray's pause path is centered at (10, 10). Fit its center to the header's 16-DIP icon box.
        if (recording) icon.Data.Transform = new TranslateTransform { X = -2, Y = -2 };
        return icon;
    }

    private static PathIcon CreatePath(string template) =>
        (PathIcon)((DataTemplate)Application.Current.Resources[template]).LoadContent();
}

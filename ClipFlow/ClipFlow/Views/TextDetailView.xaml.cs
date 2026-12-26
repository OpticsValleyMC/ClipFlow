using static ClipFlow.Core.LocalizedStrings;
using Microsoft.UI.Xaml.Controls;

namespace ClipFlow.Views;

public sealed partial class TextDetailView : UserControl
{
    public TextDetailView(string text)
    {
        InitializeComponent();
        Summary.Text = L("TextLengthFormat", text.Length) + L("TextScrollHelp");
        FullText.Text = text;
        FullText.Select(0, 0);
    }
}

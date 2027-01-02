using ClipFlow.Core;
using ClipFlow.Services;
using ClipFlow.ViewModels;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Hosting;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.ViewManagement;
using static ClipFlow.Core.LocalizedStrings;

namespace ClipFlow.Views;
public sealed partial class SettingsView : UserControl
{
    private static readonly Regex MarkdownLinkPattern = new(@"\[([^\]]+)\]\(([^)\s]+)\)", RegexOptions.Compiled);
    private ShortcutGesture? _candidate;
    private bool _savingShortcut;
    private bool _licensesDialogOpen;
    private bool _copyingVersion;
    private bool _copyVersionFeedbackActive;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _copyVersionTimer;
    internal bool IsCapturingShortcut { get; private set; }
    internal Func<Func<ContentDialog>, Task<ContentDialogResult>>? ShowDialog { get; set; }

    public SettingsView()
    {
        InitializeComponent();
        _dispatcher = DispatcherQueue;
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => RefreshHeaderBackdropMode());
        ActualThemeChanged += (_, _) => RefreshHeaderBackdropMode();
        // Data items let the ComboBox generate native containers, so the selected
        // language uses the Fluent selection visual instead of a styled ComboBoxItem.
        LanguageBox.ItemsSource = new[]
        {
            UiLanguage.Label("FollowSystem"),
            new LocalizedLabel("简体中文"),
            new LocalizedLabel("繁體中文"),
            new LocalizedLabel("English")
        };
    }

    private const float BlurPadding = 28f;
    private readonly UISettings _uiSettings = new();
    private readonly AccessibilitySettings _accessibility = new();
    private bool _settingsEventsSubscribed;
    private double _headerHeight;
    private float _lastMaskHeight = -1f;
    private readonly List<IDisposable> _headerResources = [];
    private CompositionVisualSurface? _headerSurface;
    private ContainerVisual? _headerContainer;
    private RectangleClip? _headerContainerClip;
    private SpriteVisual? _sharpVisual;
    private SpriteVisual? _softBlurVisual;
    private SpriteVisual? _deepBlurVisual;
    private CompositionLinearGradientBrush? _sharpMask;
    private CompositionLinearGradientBrush? _softBlurMask;
    private CompositionLinearGradientBrush? _deepBlurMask;
    private InsetClip? _contentClip;
    private CompositionPropertySet? _headerProps;

    private bool UseProgressiveBlur => !_accessibility.HighContrast && _uiSettings.AdvancedEffectsEnabled;

    internal void SetHeaderHeight(double height)
    {
        if (height < 0) height = 0;
        _headerHeight = height;
        HeaderGlass.Height = height;
        SettingsItems.Padding = new Thickness(28, height, 28, 40);
        UpdateHeaderCompositionGeometry();
    }

    private void SettingsItems_BringIntoViewRequested(UIElement sender, BringIntoViewRequestedEventArgs args)
    {
        // Include the obscured part of the viewport when tabbing back up the page.
        var rect = args.TargetRect;
        rect.Y -= _headerHeight;
        rect.Height += _headerHeight;
        args.TargetRect = rect;
    }

    private void HeaderGlass_Loaded(object sender, RoutedEventArgs args)
    {
        SubscribeVisualEffectSettings();
        RefreshHeaderBackdropMode();
    }

    private void HeaderGlass_Unloaded(object sender, RoutedEventArgs args)
    {
        UnsubscribeVisualEffectSettings();
        ResetCopyVersionFeedback();
        ReleaseHeaderComposition();
    }

    private void SubscribeVisualEffectSettings()
    {
        if (_settingsEventsSubscribed) return;
        _uiSettings.AdvancedEffectsEnabledChanged += OnVisualEffectSettingsChanged;
        _settingsEventsSubscribed = true;
    }

    private void UnsubscribeVisualEffectSettings()
    {
        if (!_settingsEventsSubscribed) return;
        _uiSettings.AdvancedEffectsEnabledChanged -= OnVisualEffectSettingsChanged;
        _settingsEventsSubscribed = false;
    }

    private void OnVisualEffectSettingsChanged(UISettings sender, object args) =>
        _dispatcher.TryEnqueue(RefreshHeaderBackdropMode);

    private void RefreshHeaderBackdropMode()
    {
        if (!HeaderGlass.IsLoaded || Visibility == Visibility.Collapsed)
        {
            if (Visibility == Visibility.Collapsed) ResetCopyVersionFeedback();
            ReleaseHeaderComposition();
            return;
        }

        if (!UseProgressiveBlur)
        {
            ReleaseHeaderComposition();
            BlurHost.Visibility = Visibility.Collapsed;
            HeaderGlass.Style = (Style)Resources["HeaderSolidBackdropStyle"];
            return;
        }

        HeaderGlass.ClearValue(StyleProperty);
        HeaderGlass.ClearValue(Panel.BackgroundProperty);
        BlurHost.Visibility = Visibility.Visible;
        if (_headerContainer is null) AttachHeaderComposition();
        else UpdateHeaderCompositionGeometry();
    }

    private void AttachHeaderComposition()
    {
        ReleaseHeaderComposition();
        var compositor = ElementCompositionPreview.GetElementVisual(BlurHost).Compositor;
        var scrollProps = ElementCompositionPreview.GetScrollViewerManipulationPropertySet(SettingsScroll);

        _headerProps = compositor.CreatePropertySet();
        _headerProps.InsertScalar("HeaderHeight", (float)_headerHeight);

        _contentClip = compositor.CreateInsetClip();
        var clipAnimation = compositor.CreateExpressionAnimation("Max(0.0, -scroll.Translation.Y + header.HeaderHeight)");
        clipAnimation.SetReferenceParameter("scroll", scrollProps);
        clipAnimation.SetReferenceParameter("header", _headerProps);
        _contentClip.StartAnimation("TopInset", clipAnimation);
        ElementCompositionPreview.GetElementVisual(SettingsClipHost).Clip = _contentClip;

        _headerSurface = compositor.CreateVisualSurface();
        _headerSurface.SourceVisual = ElementCompositionPreview.GetElementVisual(SettingsItems);
        var offsetAnimation = compositor.CreateExpressionAnimation("Vector2(0.0, -scroll.Translation.Y)");
        offsetAnimation.SetReferenceParameter("scroll", scrollProps);
        _headerSurface.StartAnimation("SourceOffset", offsetAnimation);

        var surfaceBrush = compositor.CreateSurfaceBrush(_headerSurface);
        surfaceBrush.Stretch = CompositionStretch.None;
        surfaceBrush.HorizontalAlignmentRatio = 0f;
        surfaceBrush.VerticalAlignmentRatio = 0f;
        _headerResources.Add(surfaceBrush);

        _sharpMask = CreateGradientMask(compositor);
        _softBlurMask = CreateGradientMask(compositor);
        _deepBlurMask = CreateGradientMask(compositor);

        _deepBlurVisual = CreateBandVisual(compositor, surfaceBrush, _deepBlurMask, blurAmount: 12f);
        _softBlurVisual = CreateBandVisual(compositor, surfaceBrush, _softBlurMask, blurAmount: 4.5f);
        _sharpVisual = CreateBandVisual(compositor, surfaceBrush, _sharpMask, blurAmount: 0f);

        var blurOpacity = compositor.CreateExpressionAnimation("Clamp(-scroll.Translation.Y / 12.0, 0.0, 1.0)");
        blurOpacity.SetReferenceParameter("scroll", scrollProps);
        _deepBlurVisual.StartAnimation("Opacity", blurOpacity);
        _softBlurVisual.StartAnimation("Opacity", blurOpacity);

        _headerContainerClip = compositor.CreateRectangleClip();
        _headerContainer = compositor.CreateContainerVisual();
        _headerContainer.Clip = _headerContainerClip;
        _headerContainer.Children.InsertAtTop(_deepBlurVisual);
        _headerContainer.Children.InsertAtTop(_softBlurVisual);
        _headerContainer.Children.InsertAtTop(_sharpVisual);
        ElementCompositionPreview.SetElementChildVisual(BlurHost, _headerContainer);

        SettingsItems.SizeChanged += SettingsItems_SizeChanged;
        UpdateHeaderCompositionGeometry();
    }

    private void SettingsItems_SizeChanged(object sender, SizeChangedEventArgs args) =>
        UpdateHeaderCompositionGeometry();

    private void UpdateHeaderCompositionGeometry()
    {
        if (_headerContainer is null || _headerSurface is null || _headerContainerClip is null
            || _sharpVisual is null || _softBlurVisual is null || _deepBlurVisual is null
            || _sharpMask is null || _softBlurMask is null || _deepBlurMask is null || _headerProps is null)
            return;

        var width = (float)Math.Max(0, SettingsItems.ActualWidth);
        var height = (float)Math.Max(0, _headerHeight);
        _headerProps.InsertScalar("HeaderHeight", height);

        BlurHost.Width = width;
        BlurHost.Height = height;

        var captureHeight = height > 0 ? height + BlurPadding : 0f;
        var captureSize = new Vector2(width, captureHeight);
        _headerSurface.SourceSize = captureSize;
        _headerContainer.Size = new Vector2(width, height);
        _headerContainerClip.Left = 0f;
        _headerContainerClip.Top = 0f;
        _headerContainerClip.Right = width;
        _headerContainerClip.Bottom = height;
        _deepBlurVisual.Size = captureSize;
        _softBlurVisual.Size = captureSize;
        _sharpVisual.Size = captureSize;

        if (height <= 0f || height == _lastMaskHeight) return;
        _lastMaskHeight = height;

        var compositor = _headerContainer.Compositor;
        var span = Math.Min(height, 72f);
        float Stop(float distFromBottom) => Math.Clamp((height - distFromBottom * (span / 72f)) / height, 0.01f, 1f);
        static Windows.UI.Color MaskAlpha(byte alpha) => Windows.UI.Color.FromArgb(alpha, 255, 255, 255);

        var relativeHeight = height / captureHeight;
        UpdateMaskStops(_sharpMask, compositor, relativeHeight,
            (0f, MaskAlpha(0)),
            (Stop(20f), MaskAlpha(0)),
            (Stop(13f), MaskAlpha(70)),
            (Stop(6f), MaskAlpha(185)),
            (1f, MaskAlpha(255)));

        UpdateMaskStops(_softBlurMask, compositor, relativeHeight,
            (0f, MaskAlpha(0)),
            (Stop(42f), MaskAlpha(0)),
            (Stop(30f), MaskAlpha(48)),
            (Stop(18f), MaskAlpha(135)),
            (Stop(9f), MaskAlpha(105)),
            (1f, MaskAlpha(0)));

        UpdateMaskStops(_deepBlurMask, compositor, relativeHeight,
            (0f, MaskAlpha(0)),
            (Stop(58f), MaskAlpha(36)),
            (Stop(44f), MaskAlpha(64)),
            (Stop(30f), MaskAlpha(76)),
            (Stop(18f), MaskAlpha(24)),
            (Stop(12f), MaskAlpha(0)),
            (1f, MaskAlpha(0)));
    }

    private static CompositionLinearGradientBrush CreateGradientMask(Compositor compositor)
    {
        var mask = compositor.CreateLinearGradientBrush();
        mask.MappingMode = CompositionMappingMode.Relative;
        mask.ExtendMode = CompositionGradientExtendMode.Clamp;
        mask.StartPoint = Vector2.Zero;
        mask.EndPoint = Vector2.UnitY;
        return mask;
    }

    private static void ClearMaskStops(CompositionLinearGradientBrush? mask)
    {
        if (mask is null) return;
        for (var i = mask.ColorStops.Count - 1; i >= 0; i--)
            mask.ColorStops[i].Dispose();
        mask.ColorStops.Clear();
    }

    private static void UpdateMaskStops(CompositionLinearGradientBrush mask, Compositor compositor, float relativeEndY,
        params (float Offset, Windows.UI.Color Color)[] stops)
    {
        mask.StartPoint = Vector2.Zero;
        mask.EndPoint = new Vector2(0f, relativeEndY);
        ClearMaskStops(mask);
        foreach (var (offset, color) in stops)
            mask.ColorStops.Add(compositor.CreateColorGradientStop(offset, color));
    }

    private SpriteVisual CreateBandVisual(Compositor compositor, CompositionSurfaceBrush surfaceBrush,
        CompositionLinearGradientBrush mask, float blurAmount)
    {
        Windows.Graphics.Effects.IGraphicsEffectSource source = blurAmount > 0f
            ? new GaussianBlurEffect
            {
                Source = new CompositionEffectSourceParameter("Content"),
                BorderMode = EffectBorderMode.Soft,
                BlurAmount = blurAmount
            }
            : new CompositionEffectSourceParameter("Content");

        using var effect = new AlphaMaskEffect
        {
            Source = source,
            AlphaMask = new CompositionEffectSourceParameter("Mask")
        };
        using var factory = compositor.CreateEffectFactory(effect);
        var brush = factory.CreateBrush();
        brush.SetSourceParameter("Content", surfaceBrush);
        brush.SetSourceParameter("Mask", mask);
        _headerResources.Add(brush);

        var visual = compositor.CreateSpriteVisual();
        visual.Brush = brush;
        if (source is IDisposable disposable) disposable.Dispose();
        return visual;
    }

    private void ReleaseHeaderComposition()
    {
        SettingsItems.SizeChanged -= SettingsItems_SizeChanged;
        _lastMaskHeight = -1f;

        if (SettingsClipHost is not null)
            ElementCompositionPreview.GetElementVisual(SettingsClipHost).Clip = null;
        if (BlurHost is not null)
            ElementCompositionPreview.SetElementChildVisual(BlurHost, null);

        _contentClip?.StopAnimation("TopInset");
        _contentClip?.Dispose();
        _contentClip = null;

        _headerSurface?.StopAnimation("SourceOffset");
        _headerSurface?.Dispose();
        _headerSurface = null;

        _deepBlurVisual?.StopAnimation("Opacity");
        _softBlurVisual?.StopAnimation("Opacity");
        _deepBlurVisual?.Dispose();
        _softBlurVisual?.Dispose();
        _sharpVisual?.Dispose();
        _deepBlurVisual = _softBlurVisual = _sharpVisual = null;

        ClearMaskStops(_sharpMask);
        ClearMaskStops(_softBlurMask);
        ClearMaskStops(_deepBlurMask);
        _sharpMask?.Dispose();
        _softBlurMask?.Dispose();
        _deepBlurMask?.Dispose();
        _sharpMask = _softBlurMask = _deepBlurMask = null;

        _headerContainerClip?.Dispose();
        _headerContainerClip = null;
        _headerContainer?.Dispose();
        _headerContainer = null;

        _headerProps?.Dispose();
        _headerProps = null;

        foreach (var resource in _headerResources) resource.Dispose();
        _headerResources.Clear();
    }

    private void Shortcut_Opened(object sender, object args)
    {
        IsCapturingShortcut = true;
        _candidate = null;
        ShortcutHint.Text = "";
        ShortcutCapture.Text = (DataContext as MainViewModel)?.ShortcutLabel ?? "";
        ShortcutSaveButton.IsEnabled = false;
        ShortcutCapture.Focus(FocusState.Programmatic);
    }

    private void Shortcut_Closed(object sender, object args) => IsCapturingShortcut = false;

    private void Shortcut_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape) { args.Handled = true; ShortcutFlyout.Hide(); return; }
        if (_savingShortcut || ShortcutGesture.Capture(args) is not { } gesture) return;
        _candidate = gesture.Error is null ? gesture : null;
        if (_candidate.HasValue) ShortcutCapture.Text = HotkeyService.Label(gesture.Modifiers, gesture.Key);
        ShortcutHint.Text = gesture.Error ?? string.Empty;
        ShortcutSaveButton.IsEnabled = _candidate.HasValue;
    }

    private async void Shortcut_Save(object sender, RoutedEventArgs args)
    {
        if (_candidate is { } shortcut)
            await SaveShortcutAsync(shortcut.Modifiers, shortcut.Key);
    }

    private async void Shortcut_Reset(object sender, RoutedEventArgs args) =>
        await SaveShortcutAsync(1, 0x56);

    private async Task SaveShortcutAsync(uint modifiers, uint key)
    {
        if (_savingShortcut || DataContext is not MainViewModel { IsReady: true } vm) return;
        _savingShortcut = true;
        ShortcutSaveButton.IsEnabled = ShortcutResetButton.IsEnabled = false;
        try
        {
            await vm.ChangeShortcutAsync(modifiers, key);
            ShortcutFlyout.Hide();
        }
        catch (Exception ex)
        {
            ShortcutHint.Text = MainViewModel.ShortcutErrorMessage(ex);
        }
        finally
        {
            _savingShortcut = false;
            ShortcutSaveButton.IsEnabled = _candidate.HasValue;
            ShortcutResetButton.IsEnabled = true;
        }
    }
    private async void Language_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || !vm.IsReady || sender is not ComboBox box
            || box.SelectedIndex < 0 || box.SelectedIndex == vm.LanguageIndex) return;

        var index = box.SelectedIndex;
        try { await vm.ChangeLanguageAsync((AppLanguage)index); }
        catch (Exception ex)
        {
            vm.ReportError(ex);
            if (box.SelectedIndex == index) box.SelectedIndex = vm.LanguageIndex;
        }
    }

    private async void CopyVersion_Click(object sender, RoutedEventArgs args)
    {
        if (_copyingVersion || DataContext is not MainViewModel vm) return;
        _copyingVersion = true;
        try
        {
            if (!await vm.CopyDiagnosticSummaryAsync())
            {
                vm.ShowNotice(L("ClipboardStillBusy"), error: true);
                return;
            }
        }
        finally { _copyingVersion = false; }

        if (!IsLoaded) return;
        _copyVersionFeedbackActive = true;
        CopyVersionIcon.Glyph = "\uE73E";
        CopyFeedback.SetIsCopied(CopyVersionButton, true);
        if (CopyVersionTip is not null)
        {
            CopyVersionTip.Content = L("VersionInfoCopied");
            CopyVersionTip.IsOpen = true;
        }
        if (_copyVersionTimer is null)
        {
            _copyVersionTimer = DispatcherQueue.CreateTimer();
            _copyVersionTimer.Interval = TimeSpan.FromMilliseconds(1500);
            _copyVersionTimer.IsRepeating = false;
            _copyVersionTimer.Tick += (_, _) => ResetCopyVersionFeedback();
        }
        _copyVersionTimer.Stop();
        _copyVersionTimer.Start();
    }

    private void ResetCopyVersionFeedback()
    {
        _copyVersionTimer?.Stop();
        if (!_copyVersionFeedbackActive) return;
        _copyVersionFeedbackActive = false;
        if (CopyVersionIcon is not null) CopyVersionIcon.Glyph = "\uE8C8";
        if (CopyVersionButton is not null) CopyFeedback.SetIsCopied(CopyVersionButton, false);
        if (CopyVersionTip is not null)
        {
            CopyVersionTip.IsOpen = false;
            UiLanguage.Bind(CopyVersionTip, ContentControl.ContentProperty, "CopyVersionInfo");
        }
    }

    private void ProjectHome_Click(object sender, RoutedEventArgs args) => _ = LaunchExternalUriAsync(AppInfo.ProjectHomeUri);
    private void ReportIssue_Click(object sender, RoutedEventArgs args) => _ = LaunchExternalUriAsync(AppInfo.ReportIssueUri);
    private void PrivacyPolicy_Click(object sender, RoutedEventArgs args) => _ = LaunchExternalUriAsync(AppInfo.PrivacyPolicyUri);
    private void RateInStore_Click(object sender, RoutedEventArgs args) => _ = LaunchExternalUriAsync(AppInfo.StoreReviewUri);

    private async Task LaunchExternalUriAsync(Uri uri)
    {
        try
        {
            var launched = uri.Scheme is "http" or "https"
                ? await Launcher.LaunchUriAsync(uri, new LauncherOptions { IgnoreAppUriHandlers = true })
                : await Launcher.LaunchUriAsync(uri);
            if (!launched)
                (DataContext as MainViewModel)?.ShowNotice(L("OpenWebLinkFailed"), error: true);
        }
        catch (COMException)
        {
            (DataContext as MainViewModel)?.ShowNotice(L("OpenWebLinkFailed"), error: true);
        }
    }

    private async void ThirdPartyLicenses_Click(object sender, RoutedEventArgs args)
    {
        if (_licensesDialogOpen || XamlRoot is null) return;
        var files = AppInfo.GetLicenseFiles();
        if (files.Count == 0)
        {
            (DataContext as MainViewModel)?.ShowNotice(L("LicenseFileUnavailable"), error: true);
            return;
        }

        _licensesDialogOpen = true;
        try
        {
            var width = Math.Clamp(ActualWidth - 96, 240, 780);
            var height = Math.Clamp(ActualHeight - 200, 200, 460);
            var listWidth = Math.Min(220, Math.Max(140, width * 0.34));

            var list = new ListView
            {
                SelectionMode = ListViewSelectionMode.Single,
                ItemsSource = files.Select(f => f.DisplayName).ToArray(),
                SelectedIndex = 0
            };
            ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
            ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
            AutomationProperties.SetName(list, L("LicenseDocumentPicker"));

            var listBorder = new Border
            {
                Style = (Style)Resources["LicenseListContainerStyle"],
                Child = list
            };

            var overviewScroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollMode = ScrollMode.Disabled,
                Padding = new Thickness(0, 0, 12, 0)
            };

            var viewer = new TextBox
            {
                IsReadOnly = true,
                AcceptsReturn = true,
                MaxLength = 0,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Visibility = Visibility.Collapsed
            };
            ScrollViewer.SetVerticalScrollBarVisibility(viewer, ScrollBarVisibility.Auto);
            ScrollViewer.SetVerticalScrollMode(viewer, ScrollMode.Enabled);
            ScrollViewer.SetHorizontalScrollBarVisibility(viewer, ScrollBarVisibility.Disabled);
            ScrollViewer.SetHorizontalScrollMode(viewer, ScrollMode.Disabled);
            AutomationProperties.SetName(viewer, L("AboutThirdPartyLicenses"));

            var rightHost = new Grid();
            rightHost.Children.Add(overviewScroll);
            rightHost.Children.Add(viewer);

            var loadGeneration = 0;
            async Task LoadSelectedAsync(int index)
            {
                if (index < 0 || index >= files.Count) return;
                var generation = ++loadGeneration;
                var item = files[index];
                try
                {
                    var text = await File.ReadAllTextAsync(item.Path);
                    if (generation != loadGeneration) return;
                    if (item.IsOverview)
                    {
                        overviewScroll.Content = BuildOverviewContent(text);
                        overviewScroll.ChangeView(null, 0, null, true);
                        overviewScroll.Visibility = Visibility.Visible;
                        viewer.Visibility = Visibility.Collapsed;
                    }
                    else
                    {
                        viewer.Text = text;
                        viewer.Select(0, 0);
                        viewer.Visibility = Visibility.Visible;
                        overviewScroll.Visibility = Visibility.Collapsed;
                        ResetTextBoxScroll(viewer);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (generation != loadGeneration) return;
                    viewer.Text = L("LicenseFileUnavailable");
                    viewer.Select(0, 0);
                    viewer.Visibility = Visibility.Visible;
                    overviewScroll.Visibility = Visibility.Collapsed;
                    ResetTextBoxScroll(viewer);
                }
            }

            list.SelectionChanged += (_, _) => _ = LoadSelectedAsync(list.SelectedIndex);
            await LoadSelectedAsync(0);
            if (XamlRoot is null) return;

            var content = new Grid { Width = width, Height = height, ColumnSpacing = 12 };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(listWidth) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.Children.Add(listBorder);
            Grid.SetColumn(rightHost, 1);
            content.Children.Add(rightHost);

            ContentDialog CreateDialog()
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    RequestedTheme = ActualTheme,
                    Title = L("AboutThirdPartyLicenses"),
                    Content = content,
                    CloseButtonText = L("Close"),
                    DefaultButton = ContentDialogButton.None
                };
                dialog.Resources["ContentDialogMaxWidth"] = width + 48;
                return dialog;
            }

            if (ShowDialog is { } show) await show(CreateDialog);
            else await CreateDialog().ShowAsync();
        }
        finally
        {
            _licensesDialogOpen = false;
        }
    }

    private static void ResetTextBoxScroll(TextBox box)
    {
        static ScrollViewer? FindScrollViewer(DependencyObject root)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is ScrollViewer scroller) return scroller;
                if (FindScrollViewer(child) is { } nested) return nested;
            }
            return null;
        }

        if (FindScrollViewer(box) is { } scroller)
            scroller.ChangeView(null, 0, null, true);
    }

    private static bool ContainsCjk(string text)
    {
        foreach (var ch in text)
        {
            if (ch is >= '\u4E00' and <= '\u9FFF' or >= '\u3400' and <= '\u4DBF'
                or >= '\u3040' and <= '\u30FF' or >= '\uAC00' and <= '\uD7AF')
                return true;
        }
        return false;
    }

    private void AppendMarkdownInlines(InlineCollection inlines, string text)
    {
        var position = 0;
        foreach (Match match in MarkdownLinkPattern.Matches(text))
        {
            if (match.Index > position)
                inlines.Add(new Run { Text = text[position..match.Index].Replace("`", "") });

            var label = match.Groups[1].Value.Replace("`", "");
            var rawUrl = match.Groups[2].Value;
            if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                var link = new Hyperlink();
                link.Inlines.Add(new Run { Text = label });
                link.Click += (_, _) => _ = LaunchExternalUriAsync(uri);
                inlines.Add(link);
            }
            else
            {
                inlines.Add(new Run { Text = label });
            }
            position = match.Index + match.Length;
        }
        if (position < text.Length)
            inlines.Add(new Run { Text = text[position..].Replace("`", "") });
    }

    private StackPanel BuildOverviewContent(string markdown)
    {
        var panel = new StackPanel { Spacing = 8, Padding = new Thickness(2, 0, 2, 8) };
        var cardStyle = (Style)Resources["LicenseOverviewCardStyle"];
        var mutedStyle = (Style)Resources["LicenseMutedTextStyle"];
        var lines = markdown.Replace("\r\n", "\n").Split('\n');

        static string StripInline(string text) =>
            MarkdownLinkPattern.Replace(text, "$1").Replace("`", "").Trim();

        static string[] SplitRow(string line) =>
            line.Trim().Trim('|').Split('|').Select(cell => cell.Trim()).ToArray();

        static bool IsSeparatorRow(string line) =>
            Regex.IsMatch(line.Trim(), @"^\|?(\s*:?-{2,}:?\s*\|)+\s*:?-{2,}:?\s*\|?$");

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (string.IsNullOrEmpty(line)) continue;

            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                var heading = new TextBlock
                {
                    FontSize = 14,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Margin = new Thickness(0, 8, 0, 2),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                };
                AppendMarkdownInlines(heading.Inlines, line[3..].Trim());
                panel.Children.Add(heading);
                continue;
            }

            if (line.StartsWith("# ", StringComparison.Ordinal)) continue;

            if (line.StartsWith('|') && i + 1 < lines.Length && IsSeparatorRow(lines[i + 1]))
            {
                var headers = SplitRow(line);
                i += 2;
                while (i < lines.Length && lines[i].Trim().StartsWith('|'))
                {
                    var cells = SplitRow(lines[i]);
                    if (cells.Length > 0 && !string.IsNullOrWhiteSpace(cells[0]))
                    {
                        var cardStack = new StackPanel { Spacing = 4 };
                        var title = new TextBlock
                        {
                            FontSize = 13,
                            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                            TextWrapping = TextWrapping.Wrap,
                            IsTextSelectionEnabled = true
                        };
                        AppendMarkdownInlines(title.Inlines, cells[0]);
                        cardStack.Children.Add(title);
                        for (var col = 1; col < cells.Length; col++)
                        {
                            if (string.IsNullOrWhiteSpace(cells[col])) continue;
                            var detail = new TextBlock { Style = mutedStyle };
                            if (col < headers.Length && !string.IsNullOrWhiteSpace(headers[col]))
                            {
                                var header = StripInline(headers[col]);
                                var separator = ContainsCjk(header) ? "：" : ": ";
                                detail.Inlines.Add(new Run { Text = header + separator });
                            }
                            AppendMarkdownInlines(detail.Inlines, cells[col]);
                            cardStack.Children.Add(detail);
                        }
                        panel.Children.Add(new Border
                        {
                            Style = cardStyle,
                            Child = cardStack
                        });
                    }
                    i++;
                }
                i--;
                continue;
            }

            var paragraph = new TextBlock { Style = mutedStyle };
            AppendMarkdownInlines(paragraph.Inlines, line);
            panel.Children.Add(paragraph);
        }

        return panel;
    }

}

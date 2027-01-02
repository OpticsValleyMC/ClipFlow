using System.ComponentModel;
using System.Numerics;
using ClipFlow.Services;
using ClipFlow.ViewModels;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using Windows.UI.ViewManagement;
using static ClipFlow.Core.LocalizedStrings;

namespace ClipFlow.Views;

public sealed partial class OobeDialog : ContentDialog
{
    private enum Step { Welcome, Startup, Shortcut, Finish }

    private const float StepStride = 22f; // 18px column + 4px ColumnSpacing

    private readonly MainViewModel _model;
    private readonly UISettings _uiSettings = new();
    private readonly AccessibilitySettings _accessibility = new();
    private Step _step;
    private bool _hasShownStep;
    private bool _saving;
    private bool _closed;
    private ShortcutGesture? _candidate;
    private Grid? _layoutRoot;
    private Rectangle? _smokeLayer;
    private Border? _backgroundElement;
    private Border? _shadowHost;
    private SpriteVisual? _shadowVisual;
    private DropShadow? _dropShadow;
    private ShapeVisual? _checkShapeVisual;
    private CompositionPathGeometry? _checkPathGeometry;
    private CompositionSpriteShape? _checkShape;
    private CompositionColorBrush? _checkStrokeBrush;

    internal OobeDialog(MainViewModel model)
    {
        InitializeComponent();
        DataContext = _model = model;
        UiLanguage.BindLanguage(this);
        PrepareAnimationTargets();
        _model.PropertyChanged += Model_PropertyChanged;
        Loaded += (_, _) =>
        {
            EnsureCheckmarkVisual();
            UpdateThemeVisuals();
            StartAmbientGlowAnimation();
            StartStepIdleAnimations(_step, isEntrance: true);
        };
        ActualThemeChanged += (_, _) => UpdateThemeVisuals();
        Unloaded += (_, _) => CleanupComposition();
        Closed += (_, _) =>
        {
            _closed = true;
            _model.PropertyChanged -= Model_PropertyChanged;
            CleanupComposition();
        };
        ShowStep(Step.Welcome);
        UpdateStartupNote();
    }

    internal async Task ShowAndCompleteAsync()
    {
        await ShowAsync();
        await _model.UpdateSettingsAsync(settings => settings with { HasCompletedOobe = true });
    }

#if DEBUG
    internal Button PrimaryForTest => (Button)GetTemplateChild("PrimaryButton");
    internal Button SkipForTest => SkipButton;
    internal Border FrameForTest => (Border)GetTemplateChild("BackgroundElement");
    internal Grid LayoutRootForTest => (Grid)GetTemplateChild("LayoutRoot");
    internal Rectangle SmokeForTest => (Rectangle)GetTemplateChild("SmokeLayerBackground");
    internal bool HasDropShadowForTest => _dropShadow is not null;
    internal bool HasCheckmarkVisualForTest => _checkShapeVisual is not null && _checkPathGeometry is not null;
#endif

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        // Collapse the secondary/left slot so the single primary CTA always spans the full footer width.
        if (GetTemplateChild("PrimaryColumn") is ColumnDefinition primaryColumn) primaryColumn.Width = new GridLength(0);
        if (GetTemplateChild("SecondSpacer") is ColumnDefinition secondSpacer) secondSpacer.Width = new GridLength(0);
        AttachShadow();
        UpdateThemeVisuals();
    }

    private void PrepareAnimationTargets()
    {
        foreach (FrameworkElement element in new FrameworkElement[]
        {
            CurrentStep, StepContent, HeroStage, IconGlow, Logo,
            WelcomeLeftCard, WelcomeRightCard, StepIcon, StepGlyph,
            PulseRing, CheckBadge, FinishRing, BackButton, SkipButton, Shortcut
        })
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        }

        SetCenter(CurrentStep, 9f, 3f);
        SetCenter(HeroStage, 210f, 58f);
        SetCenter(IconGlow, 120f, 58f);
        SetCenter(Logo, 42f, 42f);
        SetCenter(WelcomeLeftCard, 24f, 24f);
        SetCenter(WelcomeRightCard, 24f, 24f);
        SetCenter(StepIcon, 44f, 44f);
        SetCenter(StepGlyph, 28f, 28f);
        SetCenter(PulseRing, 44f, 44f);
        SetCenter(CheckBadge, 18f, 18f);
        SetCenter(FinishRing, 18f, 18f);

        ElementCompositionPreview.GetElementVisual(WelcomeLeftCard).RotationAngleInDegrees = -12f;
        ElementCompositionPreview.GetElementVisual(WelcomeRightCard).RotationAngleInDegrees = 12f;
        ElementCompositionPreview.GetElementVisual(PulseRing).Opacity = 0f;
        ElementCompositionPreview.GetElementVisual(FinishRing).Opacity = 0f;
    }

    private static void SetCenter(UIElement element, float x, float y) =>
        ElementCompositionPreview.GetElementVisual(element).CenterPoint = new Vector3(x, y, 0f);

    private void EnsureCheckmarkVisual()
    {
        if (_checkShapeVisual is not null) return;
        var hostVisual = ElementCompositionPreview.GetElementVisual(CheckMarkHost);
        var compositor = hostVisual.Compositor;

        using var builder = new CanvasPathBuilder(null);
        builder.BeginFigure(10.5f, 18.5f);
        builder.AddLine(15.6f, 23.8f);
        builder.AddLine(25.8f, 12.6f);
        builder.EndFigure(CanvasFigureLoop.Open);
        using var geometry = CanvasGeometry.CreatePath(builder);

        _checkPathGeometry = compositor.CreatePathGeometry(new CompositionPath(geometry));
        _checkPathGeometry.TrimStart = 0f;
        _checkPathGeometry.TrimEnd = 1f;

        _checkStrokeBrush = compositor.CreateColorBrush(ResolveCheckStrokeColor());
        _checkShape = compositor.CreateSpriteShape(_checkPathGeometry);
        _checkShape.StrokeBrush = _checkStrokeBrush;
        _checkShape.StrokeThickness = 2.8f;
        _checkShape.StrokeStartCap = CompositionStrokeCap.Round;
        _checkShape.StrokeEndCap = CompositionStrokeCap.Round;
        _checkShape.StrokeLineJoin = CompositionStrokeLineJoin.Round;

        _checkShapeVisual = compositor.CreateShapeVisual();
        _checkShapeVisual.Size = new Vector2(36f, 36f);
        _checkShapeVisual.Shapes.Add(_checkShape);
        ElementCompositionPreview.SetElementChildVisual(CheckMarkHost, _checkShapeVisual);
    }

    private Color ResolveCheckStrokeColor()
    {
        if (CheckMarkHost.BorderBrush is SolidColorBrush brush) return brush.Color;
        return ActualTheme == ElementTheme.Dark ? Color.FromArgb(0xFF, 0, 0, 0) : Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
    }

    private void Model_PropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MainViewModel.StartupDescription) or nameof(MainViewModel.CanChangeStartup) or "")
            UpdateStartupNote();
    }

    private void UpdateStartupNote()
    {
        var key = _model.StartupStatus.DescriptionKey;
        StartupStatusNote.Visibility = key is "StartupEnabledHelp" or "StartupDisabledHelp"
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void AttachShadow()
    {
        DetachShadow();
        _smokeLayer = GetTemplateChild("SmokeLayerBackground") as Rectangle;
        if (GetTemplateChild("LayoutRoot") is not Grid layoutRoot
            || GetTemplateChild("BackgroundElement") is not Border backgroundElement)
            return;

        _layoutRoot = layoutRoot;
        _backgroundElement = backgroundElement;
        _shadowHost = new Border
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var index = layoutRoot.Children.IndexOf(backgroundElement);
        if (index >= 0) layoutRoot.Children.Insert(index, _shadowHost);
        else layoutRoot.Children.Add(_shadowHost);

        var compositor = ElementCompositionPreview.GetElementVisual(_shadowHost).Compositor;
        _dropShadow = compositor.CreateDropShadow();
        _shadowVisual = compositor.CreateSpriteVisual();
        _shadowVisual.Shadow = _dropShadow;
        ElementCompositionPreview.SetElementChildVisual(_shadowHost, _shadowVisual);

        backgroundElement.SizeChanged += BackgroundElement_SizeChanged;
        SyncShadowSize();
    }

    private void DetachShadow()
    {
        if (_backgroundElement is not null)
        {
            _backgroundElement.SizeChanged -= BackgroundElement_SizeChanged;
            _backgroundElement = null;
        }
        if (_shadowHost is not null)
        {
            ElementCompositionPreview.SetElementChildVisual(_shadowHost, null);
            _layoutRoot?.Children.Remove(_shadowHost);
            _shadowHost = null;
        }
        _layoutRoot = null;
        _smokeLayer = null;
        _shadowVisual?.Dispose();
        _shadowVisual = null;
        _dropShadow?.Dispose();
        _dropShadow = null;
    }

    private void CleanupComposition()
    {
        StopAmbientGlowAnimation();
        StopStepAnimations();
        DetachShadow();
        if (_checkShapeVisual is not null)
        {
            ElementCompositionPreview.SetElementChildVisual(CheckMarkHost, null);
            _checkShapeVisual.Dispose();
            _checkShapeVisual = null;
        }
        _checkShape?.Dispose();
        _checkShape = null;
        _checkPathGeometry?.Dispose();
        _checkPathGeometry = null;
        _checkStrokeBrush?.Dispose();
        _checkStrokeBrush = null;
    }

    private void BackgroundElement_SizeChanged(object sender, SizeChangedEventArgs args) => SyncShadowSize();

    private void SyncShadowSize()
    {
        if (_backgroundElement is null || _shadowHost is null || _shadowVisual is null) return;
        var width = _backgroundElement.ActualWidth;
        var height = _backgroundElement.ActualHeight;
        if (width <= 0 || height <= 0) return;
        _shadowHost.Width = width;
        _shadowHost.Height = height;
        _shadowVisual.Size = new Vector2((float)Math.Max(0, width - 8), (float)Math.Max(0, height - 8));
        _shadowVisual.Offset = new Vector3(4f, 4f, 0f);
    }

    private void UpdateThemeVisuals()
    {
        var highContrast = _accessibility.HighContrast;
        var dark = ActualTheme == ElementTheme.Dark;
        if (highContrast)
        {
            IconGlow.Visibility = Visibility.Collapsed;
            ClearValue(BorderBrushProperty);
            ClearValue(BorderThicknessProperty);
            _smokeLayer?.ClearValue(Shape.FillProperty);
        }
        else
        {
            IconGlow.Visibility = Visibility.Visible;
            var accent = ResolveAccentColor(dark);
            var brush = new RadialGradientBrush();
            brush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = WithAlpha(accent, dark ? (byte)0x26 : (byte)0x22) });
            brush.GradientStops.Add(new GradientStop { Offset = 0.52, Color = WithAlpha(accent, dark ? (byte)0x0D : (byte)0x0A) });
            brush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = WithAlpha(accent, 0) });
            IconGlow.Fill = brush;

            BorderThickness = new Thickness(1);
            BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x24, 0, 0, 0));
            if (_smokeLayer is not null)
                _smokeLayer.Fill = new SolidColorBrush(Color.FromArgb(dark ? (byte)0x94 : (byte)0x66, 0, 0, 0));
        }

        if (_checkStrokeBrush is not null)
            _checkStrokeBrush.Color = ResolveCheckStrokeColor();

        if (_dropShadow is null) return;
        if (highContrast)
        {
            _dropShadow.Opacity = 0f;
            return;
        }
        _dropShadow.Opacity = 1f;
        _dropShadow.Color = dark ? Color.FromArgb(0xB8, 0, 0, 0) : Color.FromArgb(0x4D, 0, 0, 0);
        _dropShadow.BlurRadius = dark ? 48f : 38f;
        _dropShadow.Offset = new Vector3(0f, dark ? 14f : 10f, 0f);
    }

    private static Color ResolveAccentColor(bool dark)
    {
        var key = dark ? "SystemAccentColorLight1" : "SystemAccentColor";
        if (Application.Current.Resources.TryGetValue(key, out var value) && value is Color color) return color;
        return Color.FromArgb(0xFF, 0x7A, 0x8F, 0xFF);
    }

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private void ShowStep(Step step)
    {
        var previous = _step;
        var transitioning = _hasShownStep && previous != step;
        var wasBackVisible = BackButton.Visibility == Visibility.Visible;
        var wasSkipVisible = SkipButton.Visibility == Visibility.Visible;

        _step = step;
        _hasShownStep = true;
        Grid.SetColumn(CurrentStep, (int)step);
        AutomationProperties.SetName(Steps, L("OobeStep", (int)step + 1));
        BackButton.Visibility = Visible(step != Step.Welcome);
        SkipButton.Visibility = Visible(step != Step.Finish);
        WelcomeArt.Visibility = Visible(step == Step.Welcome);
        Logo.Visibility = Visible(step is Step.Welcome or Step.Finish);
        StepIcon.Visibility = Visible(step is Step.Startup or Step.Shortcut);
        PulseRing.Visibility = Visible(step is Step.Startup or Step.Shortcut);
        StepGlyph.Glyph = step == Step.Startup ? "\uE7E8" : "\uE765";
        CheckBadge.Visibility = Visible(step == Step.Finish);
        FinishRing.Visibility = Visible(step == Step.Finish);
        StartupCard.Visibility = Visible(step == Step.Startup);
        ShortcutPanel.Visibility = Visible(step == Step.Shortcut);
        Hint.Visibility = Visible(step is Step.Welcome or Step.Finish);

        (Heading.Text, Description.Text) = step switch
        {
            Step.Welcome => (L("OobeWelcome"), L("OobeIntro")),
            Step.Startup => (L("OobeStartup"), L("OobeStartupHelp")),
            Step.Shortcut => (L("OobeShortcut"), L("OobeShortcutHelp")),
            Step.Finish => (L("OobeReady"), L("OobeReadyHelp", _model.ShortcutLabel)),
            _ => throw new ArgumentOutOfRangeException(nameof(step))
        };
        AutomationProperties.SetName(this, Heading.Text);
        Hint.Text = L(step == Step.Welcome ? "OobePrivacy" : "OobeSettingsHint");
        PrimaryButtonText = L(step == Step.Finish ? "OobeFinish" : "OobeNext");
        IsPrimaryButtonEnabled = true;
        if (step == Step.Shortcut)
        {
            if (_candidate is { } saved)
            {
                Shortcut.Text = HotkeyService.Label(saved.Modifiers, saved.Key);
                ShowShortcutError(null, disablePrimary: false, shake: false);
            }
            else
            {
                Shortcut.Text = _model.ShortcutLabel;
                ShowShortcutError(_model.ShortcutStatus, disablePrimary: false, shake: false);
            }
            Shortcut.Focus(FocusState.Programmatic);
        }

        if (IsLoaded)
        {
            if (step == Step.Finish) EnsureCheckmarkVisual();
            if (transitioning)
            {
                AnimateStepTransition(previous, step,
                    fadeBack: !wasBackVisible && BackButton.Visibility == Visibility.Visible,
                    fadeSkip: !wasSkipVisible && SkipButton.Visibility == Visibility.Visible);
            }
            StartStepIdleAnimations(step, isEntrance: true);
        }

        static Visibility Visible(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AnimateStepTransition(Step from, Step to, bool fadeBack, bool fadeSkip)
    {
        if (!_uiSettings.AnimationsEnabled) return;

        var direction = to > from ? 1f : -1f;
        var compositor = ElementCompositionPreview.GetElementVisual(StepContent).Compositor;
        var easeOut = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.3f, 1f));
        var popEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1.12f), new Vector2(0.36f, 1f));

        // 1. Glide the progress pill between dots with a subtle horizontal stretch.
        var pill = ElementCompositionPreview.GetElementVisual(CurrentStep);
        var pillSlide = compositor.CreateScalarKeyFrameAnimation();
        pillSlide.InsertKeyFrame(0f, ((int)from - (int)to) * StepStride);
        pillSlide.InsertKeyFrame(1f, 0f, easeOut);
        pillSlide.Duration = TimeSpan.FromMilliseconds(260);
        pill.StartAnimation("Translation.X", pillSlide);

        var pillStretch = compositor.CreateScalarKeyFrameAnimation();
        pillStretch.InsertKeyFrame(0f, 1f);
        pillStretch.InsertKeyFrame(0.35f, 1.28f, easeOut);
        pillStretch.InsertKeyFrame(1f, 1f, easeOut);
        pillStretch.Duration = TimeSpan.FromMilliseconds(260);
        pill.StartAnimation("Scale.X", pillStretch);

        // 2. Slide and fade the step content in the navigation direction.
        var content = ElementCompositionPreview.GetElementVisual(StepContent);
        var contentSlide = compositor.CreateScalarKeyFrameAnimation();
        contentSlide.InsertKeyFrame(0f, direction * 24f);
        contentSlide.InsertKeyFrame(1f, 0f, easeOut);
        contentSlide.Duration = TimeSpan.FromMilliseconds(250);
        content.StartAnimation("Translation.X", contentSlide);

        var contentFade = compositor.CreateScalarKeyFrameAnimation();
        contentFade.InsertKeyFrame(0f, 0f);
        contentFade.InsertKeyFrame(1f, 1f, easeOut);
        contentFade.Duration = TimeSpan.FromMilliseconds(210);
        content.StartAnimation("Opacity", contentFade);

        // 3. Give the hero icon stage a tactile arrival pop.
        var hero = ElementCompositionPreview.GetElementVisual(HeroStage);
        var heroScale = compositor.CreateVector3KeyFrameAnimation();
        heroScale.InsertKeyFrame(0f, new Vector3(0.90f, 0.90f, 1f));
        heroScale.InsertKeyFrame(1f, Vector3.One, popEase);
        heroScale.Duration = TimeSpan.FromMilliseconds(300);
        hero.StartAnimation("Scale", heroScale);

        if (fadeBack) FadeIn(BackButton, compositor, easeOut);
        if (fadeSkip) FadeIn(SkipButton, compositor, easeOut);
    }

    private static void FadeIn(UIElement element, Compositor compositor, CompositionEasingFunction ease)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(180);
        visual.StartAnimation("Opacity", fade);
    }

    private void StartAmbientGlowAnimation()
    {
        StopAmbientGlowAnimation();
        if (!_uiSettings.AnimationsEnabled || IconGlow.Visibility != Visibility.Visible) return;

        var visual = ElementCompositionPreview.GetElementVisual(IconGlow);
        var compositor = visual.Compositor;
        var smooth = compositor.CreateCubicBezierEasingFunction(new Vector2(0.45f, 0f), new Vector2(0.55f, 1f));

        var scale = compositor.CreateVector3KeyFrameAnimation();
        scale.InsertKeyFrame(0f, Vector3.One);
        scale.InsertKeyFrame(0.5f, new Vector3(1.08f, 1.08f, 1f), smooth);
        scale.InsertKeyFrame(1f, Vector3.One, smooth);
        scale.Duration = TimeSpan.FromMilliseconds(3600);
        scale.IterationBehavior = AnimationIterationBehavior.Forever;
        visual.StartAnimation("Scale", scale);

        var opacity = compositor.CreateScalarKeyFrameAnimation();
        opacity.InsertKeyFrame(0f, 0.82f);
        opacity.InsertKeyFrame(0.5f, 1f, smooth);
        opacity.InsertKeyFrame(1f, 0.82f, smooth);
        opacity.Duration = TimeSpan.FromMilliseconds(3600);
        opacity.IterationBehavior = AnimationIterationBehavior.Forever;
        visual.StartAnimation("Opacity", opacity);
    }

    private void StopAmbientGlowAnimation()
    {
        var visual = ElementCompositionPreview.GetElementVisual(IconGlow);
        visual.StopAnimation("Scale");
        visual.StopAnimation("Opacity");
        visual.Scale = Vector3.One;
        visual.Opacity = 1f;
    }

    private void StopStepAnimations()
    {
        ResetVisual(Logo);
        ResetVisual(WelcomeLeftCard, rotation: -12f);
        ResetVisual(WelcomeRightCard, rotation: 12f);
        ResetVisual(StepIcon);
        ResetVisual(StepGlyph);
        ResetVisual(PulseRing, opacity: 0f);
        ResetVisual(CheckBadge);
        ResetVisual(FinishRing, opacity: 0f);
        if (_checkPathGeometry is not null)
        {
            _checkPathGeometry.StopAnimation("TrimEnd");
            _checkPathGeometry.TrimEnd = 1f;
        }
        if (_checkShapeVisual is not null)
        {
            _checkShapeVisual.StopAnimation("Opacity");
            _checkShapeVisual.Opacity = 1f;
        }
    }

    private static void ResetVisual(UIElement element, float rotation = 0f, float opacity = 1f)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Translation.X");
        visual.StopAnimation("Translation.Y");
        visual.StopAnimation("Scale");
        visual.StopAnimation("RotationAngleInDegrees");
        visual.StopAnimation("Opacity");
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        visual.Scale = Vector3.One;
        visual.RotationAngleInDegrees = rotation;
        visual.Opacity = opacity;
    }

    private void StartStepIdleAnimations(Step step, bool isEntrance)
    {
        StopStepAnimations();
        if (!_uiSettings.AnimationsEnabled) return;

        var compositor = ElementCompositionPreview.GetElementVisual(HeroStage).Compositor;
        switch (step)
        {
            case Step.Welcome:
                AnimateWelcomeStep(compositor, isEntrance);
                break;
            case Step.Startup:
                AnimateStartupStep(compositor);
                break;
            case Step.Shortcut:
                AnimateShortcutStep(compositor);
                break;
            case Step.Finish:
                AnimateFinishStep(compositor);
                break;
        }
    }

    private void AnimateWelcomeStep(Compositor compositor, bool isEntrance)
    {
        var smooth = compositor.CreateCubicBezierEasingFunction(new Vector2(0.45f, 0f), new Vector2(0.55f, 1f));
        var easeOut = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.3f, 1f));

        // Center ClipFlow logo: gentle calm levitation.
        StartFloat(Logo, compositor, smooth, amplitude: -4.5f, durationMs: 3200, delayMs: 0);

        // Left & right mini cards: fan out smoothly on arrival, then float and rock out of phase.
        AnimateWelcomeCard(WelcomeLeftCard, compositor, smooth, easeOut,
            fanFromX: 22f, floatAmplitude: -5.5f, baseAngle: -12f, rockDelta: 3.5f,
            durationMs: 3600, entranceDelayMs: isEntrance ? 40 : 0, floatDelayMs: 120);
        AnimateWelcomeCard(WelcomeRightCard, compositor, smooth, easeOut,
            fanFromX: -22f, floatAmplitude: 5.5f, baseAngle: 12f, rockDelta: -3.5f,
            durationMs: 3900, entranceDelayMs: isEntrance ? 90 : 0, floatDelayMs: 240);
    }

    private static void AnimateWelcomeCard(
        UIElement card,
        Compositor compositor,
        CompositionEasingFunction smooth,
        CompositionEasingFunction easeOut,
        float fanFromX,
        float floatAmplitude,
        float baseAngle,
        float rockDelta,
        int durationMs,
        int entranceDelayMs,
        int floatDelayMs)
    {
        var visual = ElementCompositionPreview.GetElementVisual(card);

        var fanX = compositor.CreateScalarKeyFrameAnimation();
        fanX.InsertKeyFrame(0f, fanFromX);
        fanX.InsertKeyFrame(1f, 0f, easeOut);
        fanX.Duration = TimeSpan.FromMilliseconds(360);
        if (entranceDelayMs > 0)
        {
            fanX.DelayTime = TimeSpan.FromMilliseconds(entranceDelayMs);
            fanX.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        visual.StartAnimation("Translation.X", fanX);

        var popScale = compositor.CreateVector3KeyFrameAnimation();
        popScale.InsertKeyFrame(0f, new Vector3(0.84f, 0.84f, 1f));
        popScale.InsertKeyFrame(1f, Vector3.One, easeOut);
        popScale.Duration = TimeSpan.FromMilliseconds(360);
        if (entranceDelayMs > 0)
        {
            popScale.DelayTime = TimeSpan.FromMilliseconds(entranceDelayMs);
            popScale.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        visual.StartAnimation("Scale", popScale);

        StartFloat(card, compositor, smooth, floatAmplitude, durationMs, floatDelayMs);

        var rock = compositor.CreateScalarKeyFrameAnimation();
        rock.InsertKeyFrame(0f, baseAngle);
        rock.InsertKeyFrame(0.5f, baseAngle + rockDelta, smooth);
        rock.InsertKeyFrame(1f, baseAngle, smooth);
        rock.Duration = TimeSpan.FromMilliseconds(durationMs);
        rock.DelayTime = TimeSpan.FromMilliseconds(floatDelayMs);
        rock.IterationBehavior = AnimationIterationBehavior.Forever;
        visual.StartAnimation("RotationAngleInDegrees", rock);
    }

    private static void StartFloat(
        UIElement element,
        Compositor compositor,
        CompositionEasingFunction smooth,
        float amplitude,
        int durationMs,
        int delayMs)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var floatY = compositor.CreateScalarKeyFrameAnimation();
        floatY.InsertKeyFrame(0f, 0f);
        floatY.InsertKeyFrame(0.5f, amplitude, smooth);
        floatY.InsertKeyFrame(1f, 0f, smooth);
        floatY.Duration = TimeSpan.FromMilliseconds(durationMs);
        if (delayMs > 0) floatY.DelayTime = TimeSpan.FromMilliseconds(delayMs);
        floatY.IterationBehavior = AnimationIterationBehavior.Forever;
        visual.StartAnimation("Translation.Y", floatY);
    }

    private void AnimateStartupStep(Compositor compositor)
    {
        var smooth = compositor.CreateCubicBezierEasingFunction(new Vector2(0.45f, 0f), new Vector2(0.55f, 1f));
        var easeOut = compositor.CreateCubicBezierEasingFunction(new Vector2(0.12f, 0.85f), new Vector2(0.28f, 1f));

        // Power glyph: quiet standby breathing.
        var glyph = ElementCompositionPreview.GetElementVisual(StepGlyph);
        var breathe = compositor.CreateVector3KeyFrameAnimation();
        breathe.InsertKeyFrame(0f, Vector3.One);
        breathe.InsertKeyFrame(0.35f, new Vector3(1.07f, 1.07f, 1f), smooth);
        breathe.InsertKeyFrame(0.70f, Vector3.One, smooth);
        breathe.InsertKeyFrame(1f, Vector3.One);
        breathe.Duration = TimeSpan.FromMilliseconds(2600);
        breathe.IterationBehavior = AnimationIterationBehavior.Forever;
        glyph.StartAnimation("Scale", breathe);

        var pulseOpacity = compositor.CreateScalarKeyFrameAnimation();
        pulseOpacity.InsertKeyFrame(0f, 0.86f);
        pulseOpacity.InsertKeyFrame(0.35f, 1f, smooth);
        pulseOpacity.InsertKeyFrame(0.70f, 0.86f, smooth);
        pulseOpacity.InsertKeyFrame(1f, 0.86f);
        pulseOpacity.Duration = TimeSpan.FromMilliseconds(2600);
        pulseOpacity.IterationBehavior = AnimationIterationBehavior.Forever;
        glyph.StartAnimation("Opacity", pulseOpacity);

        // Soft expanding accent halo behind the rounded icon card.
        var ring = ElementCompositionPreview.GetElementVisual(PulseRing);
        var ringScale = compositor.CreateVector3KeyFrameAnimation();
        ringScale.InsertKeyFrame(0f, Vector3.One);
        ringScale.InsertKeyFrame(0.62f, new Vector3(1.24f, 1.24f, 1f), easeOut);
        ringScale.InsertKeyFrame(1f, new Vector3(1.24f, 1.24f, 1f));
        ringScale.Duration = TimeSpan.FromMilliseconds(2600);
        ringScale.DelayTime = TimeSpan.FromMilliseconds(180);
        ringScale.IterationBehavior = AnimationIterationBehavior.Forever;
        ring.StartAnimation("Scale", ringScale);

        var ringOpacity = compositor.CreateScalarKeyFrameAnimation();
        ringOpacity.InsertKeyFrame(0f, 0.40f);
        ringOpacity.InsertKeyFrame(0.62f, 0f, easeOut);
        ringOpacity.InsertKeyFrame(1f, 0f);
        ringOpacity.Duration = TimeSpan.FromMilliseconds(2600);
        ringOpacity.DelayTime = TimeSpan.FromMilliseconds(180);
        ringOpacity.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        ringOpacity.IterationBehavior = AnimationIterationBehavior.Forever;
        ring.StartAnimation("Opacity", ringOpacity);
    }

    private void AnimateShortcutStep(Compositor compositor)
    {
        var easeOut = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.3f, 1f));
        var duration = TimeSpan.FromMilliseconds(2800);

        // Periodic tactile "Alt + V" double-tap micro-motion on the keyboard icon.
        var glyph = ElementCompositionPreview.GetElementVisual(StepGlyph);
        var tapY = compositor.CreateScalarKeyFrameAnimation();
        tapY.InsertKeyFrame(0f, 0f);
        tapY.InsertKeyFrame(0.46f, 0f);
        tapY.InsertKeyFrame(0.53f, 2.5f, easeOut);
        tapY.InsertKeyFrame(0.60f, -0.5f, easeOut);
        tapY.InsertKeyFrame(0.67f, 3.0f, easeOut);
        tapY.InsertKeyFrame(0.76f, -1.0f, easeOut);
        tapY.InsertKeyFrame(0.86f, 0f, easeOut);
        tapY.InsertKeyFrame(1f, 0f);
        tapY.Duration = duration;
        tapY.IterationBehavior = AnimationIterationBehavior.Forever;
        glyph.StartAnimation("Translation.Y", tapY);

        var tilt = compositor.CreateScalarKeyFrameAnimation();
        tilt.InsertKeyFrame(0f, 0f);
        tilt.InsertKeyFrame(0.46f, 0f);
        tilt.InsertKeyFrame(0.53f, -4.5f, easeOut);
        tilt.InsertKeyFrame(0.67f, 3.5f, easeOut);
        tilt.InsertKeyFrame(0.84f, 0f, easeOut);
        tilt.InsertKeyFrame(1f, 0f);
        tilt.Duration = duration;
        tilt.IterationBehavior = AnimationIterationBehavior.Forever;
        glyph.StartAnimation("RotationAngleInDegrees", tilt);

        var card = ElementCompositionPreview.GetElementVisual(StepIcon);
        var press = compositor.CreateVector3KeyFrameAnimation();
        press.InsertKeyFrame(0f, Vector3.One);
        press.InsertKeyFrame(0.46f, Vector3.One);
        press.InsertKeyFrame(0.53f, new Vector3(0.955f, 0.955f, 1f), easeOut);
        press.InsertKeyFrame(0.60f, new Vector3(1.015f, 1.015f, 1f), easeOut);
        press.InsertKeyFrame(0.67f, new Vector3(0.945f, 0.945f, 1f), easeOut);
        press.InsertKeyFrame(0.77f, new Vector3(1.02f, 1.02f, 1f), easeOut);
        press.InsertKeyFrame(0.88f, Vector3.One, easeOut);
        press.InsertKeyFrame(1f, Vector3.One);
        press.Duration = duration;
        press.IterationBehavior = AnimationIterationBehavior.Forever;
        card.StartAnimation("Scale", press);

        // Synced subtle ripple on the second key press.
        var ring = ElementCompositionPreview.GetElementVisual(PulseRing);
        var ringScale = compositor.CreateVector3KeyFrameAnimation();
        ringScale.InsertKeyFrame(0f, Vector3.One);
        ringScale.InsertKeyFrame(0.66f, Vector3.One);
        ringScale.InsertKeyFrame(0.94f, new Vector3(1.18f, 1.18f, 1f), easeOut);
        ringScale.InsertKeyFrame(1f, Vector3.One);
        ringScale.Duration = duration;
        ringScale.IterationBehavior = AnimationIterationBehavior.Forever;
        ring.StartAnimation("Scale", ringScale);

        var ringOpacity = compositor.CreateScalarKeyFrameAnimation();
        ringOpacity.InsertKeyFrame(0f, 0f);
        ringOpacity.InsertKeyFrame(0.65f, 0f);
        ringOpacity.InsertKeyFrame(0.67f, 0.34f);
        ringOpacity.InsertKeyFrame(0.94f, 0f, easeOut);
        ringOpacity.InsertKeyFrame(1f, 0f);
        ringOpacity.Duration = duration;
        ringOpacity.IterationBehavior = AnimationIterationBehavior.Forever;
        ring.StartAnimation("Opacity", ringOpacity);
    }

    private void AnimateFinishStep(Compositor compositor)
    {
        EnsureCheckmarkVisual();
        var smooth = compositor.CreateCubicBezierEasingFunction(new Vector2(0.45f, 0f), new Vector2(0.55f, 1f));
        var drawEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f));
        var ringEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.12f, 0.85f), new Vector2(0.28f, 1f));

        // 1. Checkmark badge pops in with a spring overshoot.
        var badge = ElementCompositionPreview.GetElementVisual(CheckBadge);
        var badgeScale = compositor.CreateVector3KeyFrameAnimation();
        badgeScale.InsertKeyFrame(0f, new Vector3(0.01f, 0.01f, 1f));
        badgeScale.InsertKeyFrame(0.62f, new Vector3(1.18f, 1.18f, 1f), drawEase);
        badgeScale.InsertKeyFrame(0.84f, new Vector3(0.95f, 0.95f, 1f), smooth);
        badgeScale.InsertKeyFrame(1f, Vector3.One, smooth);
        badgeScale.Duration = TimeSpan.FromMilliseconds(380);
        badgeScale.DelayTime = TimeSpan.FromMilliseconds(90);
        badgeScale.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        badge.StartAnimation("Scale", badgeScale);

        var badgeFade = compositor.CreateScalarKeyFrameAnimation();
        badgeFade.InsertKeyFrame(0f, 0f);
        badgeFade.InsertKeyFrame(0.35f, 1f, drawEase);
        badgeFade.InsertKeyFrame(1f, 1f);
        badgeFade.Duration = TimeSpan.FromMilliseconds(220);
        badgeFade.DelayTime = TimeSpan.FromMilliseconds(90);
        badgeFade.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        badge.StartAnimation("Opacity", badgeFade);

        // 2. Vector checkmark draws itself from tail to tip once the badge lands.
        if (_checkPathGeometry is not null && _checkShapeVisual is not null)
        {
            var strokeOpacity = compositor.CreateScalarKeyFrameAnimation();
            strokeOpacity.InsertKeyFrame(0f, 0f);
            strokeOpacity.InsertKeyFrame(0.01f, 1f);
            strokeOpacity.InsertKeyFrame(1f, 1f);
            strokeOpacity.Duration = TimeSpan.FromMilliseconds(360);
            strokeOpacity.DelayTime = TimeSpan.FromMilliseconds(220);
            strokeOpacity.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            _checkShapeVisual.StartAnimation("Opacity", strokeOpacity);

            var trim = compositor.CreateScalarKeyFrameAnimation();
            trim.InsertKeyFrame(0f, 0f);
            trim.InsertKeyFrame(1f, 1f, drawEase);
            trim.Duration = TimeSpan.FromMilliseconds(360);
            trim.DelayTime = TimeSpan.FromMilliseconds(220);
            trim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            _checkPathGeometry.StartAnimation("TrimEnd", trim);
        }

        // 3. Celebratory accent ring radiates on arrival and pulses softly every few seconds at rest.
        var ring = ElementCompositionPreview.GetElementVisual(FinishRing);
        var ringCycle = TimeSpan.FromMilliseconds(4200);
        var ringScale = compositor.CreateVector3KeyFrameAnimation();
        ringScale.InsertKeyFrame(0f, new Vector3(0.92f, 0.92f, 1f));
        ringScale.InsertKeyFrame(0.15f, new Vector3(1.75f, 1.75f, 1f), ringEase);
        ringScale.InsertKeyFrame(1f, new Vector3(1.75f, 1.75f, 1f));
        ringScale.Duration = ringCycle;
        ringScale.DelayTime = TimeSpan.FromMilliseconds(150);
        ringScale.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        ringScale.IterationBehavior = AnimationIterationBehavior.Forever;
        ring.StartAnimation("Scale", ringScale);

        var ringOpacity = compositor.CreateScalarKeyFrameAnimation();
        ringOpacity.InsertKeyFrame(0f, 0.55f);
        ringOpacity.InsertKeyFrame(0.15f, 0f, ringEase);
        ringOpacity.InsertKeyFrame(1f, 0f);
        ringOpacity.Duration = ringCycle;
        ringOpacity.DelayTime = TimeSpan.FromMilliseconds(150);
        ringOpacity.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        ringOpacity.IterationBehavior = AnimationIterationBehavior.Forever;
        ring.StartAnimation("Opacity", ringOpacity);

        // 4. Logo and checkmark badge gently levitate together once settled.
        StartFloat(Logo, compositor, smooth, amplitude: -3.5f, durationMs: 3200, delayMs: 520);
        StartFloat(CheckBadge, compositor, smooth, amplitude: -3.5f, durationMs: 3200, delayMs: 520);
        StartFloat(FinishRing, compositor, smooth, amplitude: -3.5f, durationMs: 3200, delayMs: 520);
    }

    private void PulseStepIcon()
    {
        if (!_uiSettings.AnimationsEnabled || !IsLoaded) return;
        // Animate HeroStage so we compose cleanly over StepIcon's own idle loop without desyncing it.
        var visual = ElementCompositionPreview.GetElementVisual(HeroStage);
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.3f, 1f));
        var bounce = compositor.CreateVector3KeyFrameAnimation();
        bounce.InsertKeyFrame(0f, Vector3.One);
        bounce.InsertKeyFrame(0.35f, new Vector3(0.94f, 0.94f, 1f), ease);
        bounce.InsertKeyFrame(0.72f, new Vector3(1.05f, 1.05f, 1f), ease);
        bounce.InsertKeyFrame(1f, Vector3.One, ease);
        bounce.Duration = TimeSpan.FromMilliseconds(260);
        visual.StartAnimation("Scale", bounce);
    }

    private void ShakeShortcutBox()
    {
        if (!_uiSettings.AnimationsEnabled || !IsLoaded) return;
        var visual = ElementCompositionPreview.GetElementVisual(Shortcut);
        var compositor = visual.Compositor;
        var shake = compositor.CreateScalarKeyFrameAnimation();
        shake.InsertKeyFrame(0f, 0f);
        shake.InsertKeyFrame(0.2f, -6f);
        shake.InsertKeyFrame(0.4f, 6f);
        shake.InsertKeyFrame(0.6f, -4f);
        shake.InsertKeyFrame(0.8f, 4f);
        shake.InsertKeyFrame(1f, 0f);
        shake.Duration = TimeSpan.FromMilliseconds(260);
        visual.StartAnimation("Translation.X", shake);
    }

    private void StartupToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_step == Step.Startup && StartupToggle.IsOn) PulseStepIcon();
    }

    private void Back_Click(object sender, RoutedEventArgs args)
    {
        if (_saving || _step == Step.Welcome) return;
        ShowStep(_step - 1);
    }

    private void Skip_Click(object sender, RoutedEventArgs args)
    {
        if (_saving) return;
        Hide();
    }

    private void Dialog_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != Windows.System.VirtualKey.Escape) return;
        args.Handled = true;
        if (!_saving) Hide();
    }

    // The active global shortcut arrives as WM_HOTKEY instead of a XAML key event.
    internal void UseCurrentShortcut()
    {
        if (_saving || _step != Step.Shortcut) return;
        _candidate = null;
        Shortcut.Text = _model.ShortcutLabel;
        ShowShortcutError(_model.ShortcutStatus, disablePrimary: false, shake: false);
    }

    private void Shortcut_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_saving) return;
        if (ShortcutGesture.Capture(args) is { } gesture) SetShortcut(gesture);
    }

    internal void SetShortcut(ShortcutGesture gesture)
    {
        _candidate = gesture.Error is null ? gesture : null;
        Shortcut.Text = gesture.Error is null ? HotkeyService.Label(gesture.Modifiers, gesture.Key) : _model.ShortcutLabel;
        ShowShortcutError(gesture.Error, disablePrimary: true, shake: true);
        if (gesture.Error is null) PulseStepIcon();
    }

    private void ShowShortcutError(string? message, bool disablePrimary, bool shake)
    {
        ShortcutError.Text = message ?? string.Empty;
        ShortcutError.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        IsPrimaryButtonEnabled = !disablePrimary || string.IsNullOrEmpty(message);
        if (shake && !string.IsNullOrEmpty(message)) ShakeShortcutBox();
    }

    private void SetNavigationEnabled(bool enabled, bool enablePrimary = true)
    {
        BackButton.IsEnabled = enabled;
        SkipButton.IsEnabled = enabled;
        Shortcut.IsEnabled = enabled;
        IsPrimaryButtonEnabled = enabled && enablePrimary;
    }

    private async void Next_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_saving)
        {
            args.Cancel = true;
            return;
        }
        if (_step == Step.Finish) return;
        args.Cancel = true;
        if (_step == Step.Shortcut && _candidate is { } shortcut)
        {
            _saving = true;
            SetNavigationEnabled(false);
            var failed = false;
            var deferral = args.GetDeferral();
            try
            {
                await _model.ChangeShortcutAsync(shortcut.Modifiers, shortcut.Key);
            }
            catch (Exception ex) when (ex is MainViewModel.ShortcutException or IOException)
            {
                failed = true;
                _candidate = null;
                if (!_closed && _step == Step.Shortcut)
                    ShowShortcutError(MainViewModel.ShortcutErrorMessage(ex), disablePrimary: true, shake: true);
                return;
            }
            finally
            {
                _saving = false;
                SetNavigationEnabled(true, enablePrimary: !failed);
                deferral.Complete();
            }
            if (_closed || _step != Step.Shortcut) return;
            _candidate = null;
        }
        ShowStep(_step + 1);
    }
}

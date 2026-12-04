using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using VideoConverterUI.Animations;
using VideoConverterUI.Services;

namespace VideoConverterUI.Controls;

/// <summary>
/// glisse's segmented control for any number of RadioButtons, as the main window's Upload / Download toggle works:
/// a capsule track with a thumb under the chosen segment. Under Liquid the thumb lifts into a clear lens (surface
/// <c>SegmentLens</c>) when pressed or when the choice changes, slides, follows a drag, and settles back into the thumb
/// only once it has arrived. Its Child is the panel of RadioButtons (usually a one-row UniformGrid, style
/// <c>GlassSegmentItem</c>). Under Liquid the control takes the mouse itself: a tap or a drag ends in IsChecked plus a
/// Click event on the chosen button; without Liquid the buttons click as usual. Sits on a surface (the Editor's inspector glass), so the track is a plain fill.
/// </summary>
public sealed class GlassSegmentedControl : Border
{
    private static readonly Spring SlideDrag = new(0.1257, 0.94);
    private static readonly Spring SlideTravel = GlassSwitch.SettleSpring;
    private static readonly Spring LiftDrag = new(0.2618, 0.921);
    private static readonly Spring LiftRest = new(0.2417, 0.919);
    private const double CatchUp = 12;  // this close to the pointer, the thumb stops easing and stays under it
    private const double HoleFrom = 0.25;  // lift from which the labels under the lens are cut away (the lens is opaque)
    private const double Inset = 2;
    // glisse's lens is 24 px wider and 16 px taller than the main window's 28 px thumb: kept as shares of the thumb.
    private const double LensGrowX = 24.0 / 28, LensGrowY = 16.0 / 28;

    private static readonly DependencyProperty PillXProperty = DependencyProperty.Register("PillX", typeof(double),
        typeof(GlassSegmentedControl), new PropertyMetadata(0.0, (d, _) => ((GlassSegmentedControl)d).Paint()));
    private static readonly DependencyProperty PillLiftProperty = DependencyProperty.Register("PillLift", typeof(double),
        typeof(GlassSegmentedControl), new PropertyMetadata(0.0, (d, _) => ((GlassSegmentedControl)d).Paint()));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(nameof(TrackBrush), typeof(Brush),
        typeof(GlassSegmentedControl), new PropertyMetadata(null, (d, e) => ((GlassSegmentedControl)d)._fill.Background = (Brush?)e.NewValue));

    /// <summary>The track's fill; the theme's Tint0D unless set.</summary>
    public Brush? TrackBrush { get => (Brush?)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }

    private readonly Grid _root = new();
    private readonly Grid _bedHost = new();  // clipped around the lens while it is opaque, so the labels aren't shown twice
    private readonly Grid _bed = new();      // what the lens shows: the labels
    private readonly Border _fill = new();
    private readonly Border _thumb = new() { HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false };
    private readonly TranslateTransform _thumbMove = new();
    private readonly Canvas _lensLayer = new() { IsHitTestVisible = false };
    private readonly LiquidGlassPanel _lens = new()
    {
        Surface = GlassSurfaces.SegmentLens,
        AdaptiveContrast = false,
        TextShadow = false,
        OpaqueBase = false,  // the track's fill is see-through: the glass it sits on shows through the lens too
        Visibility = Visibility.Collapsed,
    };
    private Panel? _items;

    private bool _pressed, _moved, _caught;
    private double _downX, _anchorX;

    public GlassSegmentedControl()
    {
        _fill.SetResourceReference(Border.BackgroundProperty, "Tint0D");
        _thumb.SetResourceReference(Border.BackgroundProperty, "SegmentThumb");
        _thumb.Margin = new Thickness(Inset);
        _thumb.RenderTransform = _thumbMove;
        _lens.BackdropSource = _bed;

        // The fill and the thumb lie under the labels but outside what the lens shows: through the clear lens they are
        // the real ones, so the thumb fading out and back in isn't drawn twice (that glowed) and the fill isn't doubled.
        _root.Children.Add(_fill);
        _root.Children.Add(_thumb);
        _bedHost.Children.Add(_bed);
        _root.Children.Add(_bedHost);
        _lensLayer.Children.Add(_lens);
        _root.Children.Add(_lensLayer);

        Background = Brushes.Transparent;  // the whole track takes the press, not just the labels
        SizeChanged += (_, _) => Layout();
        Loaded += (_, _) => Snap();
        PreviewMouseLeftButtonDown += OnDown;
        PreviewMouseMove += OnMove;
        PreviewMouseLeftButtonUp += OnUp;
        LostMouseCapture += OnCaptureLost;
        AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler(OnItemChecked));
        IsEnabledChanged += (_, _) => UpdateThumbDim();
    }

    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);
        // The Child given in XAML is the segments' panel; it moves onto the bed, over the thumb.
        if (Child is Panel items && !ReferenceEquals(items, _root))
        {
            Child = null;
            _items = items;
            _items.Margin = new Thickness(Inset);
            _bed.Children.Add(_items);
            foreach (var rb in Buttons) rb.IsEnabledChanged += (_, _) => UpdateThumbDim();
        }
        Child = _root;
    }

    private IEnumerable<RadioButton> Buttons => _items?.Children.OfType<RadioButton>() ?? [];
    private int Count => Math.Max(1, _items?.Children.OfType<RadioButton>().Count() ?? 1);
    private double Slot => _bed.ActualWidth > 0 ? (_bed.ActualWidth - 2 * Inset) / Count : 0;
    private double MaxX => Slot * (Count - 1);

    private int CheckedIndex
    {
        get
        {
            int i = 0;
            foreach (var rb in Buttons)
            {
                if (rb.IsChecked == true) return i;
                i++;
            }
            return 0;
        }
    }

    private RadioButton? ButtonAt(int index) => Buttons.ElementAtOrDefault(index);

    private bool Animates => IsLoaded && IsVisible && !FluidMotion.AnimationsDisabled && !SettingsService.Current.EnablePerformanceMode;
    private bool UsesLens => Animates && Liquid.IsActive;

    private void Layout()
    {
        double h = ActualHeight;
        if (h <= 0) return;
        CornerRadius = new CornerRadius(h / 2);
        _fill.CornerRadius = new CornerRadius(h / 2);
        _thumb.Width = Math.Max(0, Slot);
        _thumb.CornerRadius = new CornerRadius(Math.Max(0, h / 2 - Inset));
        if (!_pressed && !Liquid.IsMoving(this, PillXProperty)) Snap();
        else Paint();
    }

    private void UpdateThumbDim() => Paint();

    /// <summary>Puts the thumb under the chosen segment at once, the lens down.</summary>
    private void Snap()
    {
        BeginAnimation(PillXProperty, null);
        BeginAnimation(PillLiftProperty, null);
        SetValue(PillXProperty, CheckedIndex * Slot);
        SetValue(PillLiftProperty, 0.0);
        UpdateThumbDim();
        Paint();
    }

    /// <summary>The thumb's place and fade and the lens's rectangle, from the slide and the lift.</summary>
    private void Paint()
    {
        double x = (double)GetValue(PillXProperty), lift = Math.Clamp((double)GetValue(PillLiftProperty), 0, 1);
        _thumbMove.X = x;
        bool dim = !IsEnabled || !(ButtonAt(CheckedIndex)?.IsEnabled ?? true);
        double rest = dim ? 0.4 : 1;
        _thumb.Opacity = rest * (1 - Math.Clamp(lift / 0.5, 0, 1));  // the lens shrinks back into the thumb

        if (lift <= 0.01 || _thumb.ActualHeight <= 0)
        {
            if (_lens.Visibility != Visibility.Collapsed) _lens.Visibility = Visibility.Collapsed;
            _bedHost.Clip = null;
            return;
        }
        double tw = _thumb.ActualWidth, th = _thumb.ActualHeight;
        double gx = th * LensGrowX * lift, gy = th * LensGrowY * lift;
        double left = Inset + x - gx / 2, top = Inset - gy / 2, w = tw + gx, hgt = th + gy;
        _lens.Width = w;
        _lens.Height = hgt;
        Canvas.SetLeft(_lens, left);
        Canvas.SetTop(_lens, top);
        _lens.Opacity = Math.Clamp(lift / 0.25, 0, 1);
        _lens.Visibility = Visibility.Visible;

        // The real labels make way under the lens, which shows them bent at its rim, but only once the lens is opaque:
        // a hole under a half-faded lens flashed dark.
        if (lift < HoleFrom)
        {
            _bedHost.Clip = null;
            return;
        }
        _bedHost.Clip = new CombinedGeometry(GeometryCombineMode.Exclude,
            new RectangleGeometry(new Rect(-1, -1, ActualWidth + 2, ActualHeight + 2)),
            new RectangleGeometry(new Rect(left, top, w, hgt), hgt / 2, hgt / 2));
    }

    /// <summary>Takes the thumb from whatever animated it last.</summary>
    private void TakeOver()
    {
        if (Liquid.IsMoving(this, PillXProperty)) return;
        double x = (double)GetValue(PillXProperty);
        BeginAnimation(PillXProperty, null);
        SetValue(PillXProperty, x);
    }

    /// <summary>Slides the lifted thumb to the chosen segment, then lets it down.</summary>
    private void Settle()
    {
        double target = CheckedIndex * Slot;
        if (!UsesLens)
        {
            Glide(target);
            return;
        }
        void Land() => Liquid.To(this, PillLiftProperty, 0, LiftRest);
        if (Math.Abs((double)GetValue(PillXProperty) - target) < 0.3)
        {
            Liquid.To(this, PillXProperty, target, SlideTravel, min: 0, max: MaxX);
            Land();
            return;
        }
        Liquid.To(this, PillXProperty, target, SlideTravel, min: 0, max: MaxX, precision: 0.005, done: Land);
    }

    /// <summary>Without the lens: the thumb just slides (or jumps, with animations off).</summary>
    private void Glide(double target)
    {
        BeginAnimation(PillLiftProperty, null);
        SetValue(PillLiftProperty, 0.0);
        if (!Animates) { Snap(); return; }
        BeginAnimation(PillXProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(320)) { EasingFunction = AppleSpringEase.Snappy });
    }

    private void OnItemChecked(object sender, RoutedEventArgs e)
    {
        UpdateThumbDim();
        if (_pressed || Slot <= 0) return;  // the press settles it when it ends
        if (!UsesLens) { Glide(CheckedIndex * Slot); return; }
        // As the switches do: the thumb lifts into the lens, slides, and settles only once it has arrived.
        TakeOver();
        Liquid.To(this, PillLiftProperty, 1, LiftDrag);
        Settle();
    }

    // ═══ Pressing and dragging (under Liquid) ═══
    // The control takes the press itself (the buttons stay the controls for the keyboard): a tap chooses the segment it
    // ends on, a drag the one the thumb is let go over. Once the thumb has caught up with the pointer it stays under it.

    /// <summary>The thumb stops at the ends: no give past them.</summary>
    private double ClampX(double x) => Math.Clamp(x, 0, MaxX);

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        if (!UsesLens || Slot <= 0 || !IsEnabled) return;
        double downX = e.GetPosition(_bed).X - Inset;
        int index = Math.Clamp((int)(downX / Slot), 0, Count - 1);
        if (ButtonAt(index) is not { IsEnabled: true }) return;
        e.Handled = true;  // no press for the button: the tap is chosen here, on release
        _pressed = true;
        _moved = false;
        _caught = false;
        _downX = downX;
        _anchorX = index * Slot;
        TakeOver();
        CaptureMouse();
        Liquid.To(this, PillXProperty, _anchorX, SlideTravel, min: 0, max: MaxX);
        Liquid.To(this, PillLiftProperty, 1, LiftDrag);
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (!_pressed) return;
        double dx = e.GetPosition(_bed).X - Inset - _downX;
        if (!_moved && Math.Abs(dx) <= 4) return;
        _moved = true;
        double goal = ClampX(_anchorX + dx);
        double now = (double)GetValue(PillXProperty);
        // Resting under the pressed segment already (no trip to make): straight onto the pointer.
        if (!_caught && Math.Abs(now - _anchorX) < 1) _caught = true;
        if (_caught || Math.Abs(goal - now) <= CatchUp)
        {
            // Under the pointer, frame for frame.
            _caught = true;
            BeginAnimation(PillXProperty, null);
            SetValue(PillXProperty, goal);
            return;
        }
        Liquid.To(this, PillXProperty, goal, SlideDrag);  // still on its way to the pressed segment: catch up quickly
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pressed) return;
        _pressed = false;
        e.Handled = true;
        var at = e.GetPosition(_bed);
        int index;
        if (_moved)
            index = Math.Clamp((int)Math.Round(Math.Clamp(_anchorX + (at.X - Inset - _downX), 0, MaxX) / Slot), 0, Count - 1);
        else
        {
            // A tap counts if it ends on (or near) the track.
            bool near = at.Y >= -24 && at.Y <= _bed.ActualHeight + 24 && at.X >= -24 && at.X <= _bed.ActualWidth + 24;
            index = near ? (int)Math.Round(_anchorX / Slot) : CheckedIndex;
        }
        ReleaseMouseCapture();
        if (index != CheckedIndex && ButtonAt(index) is { IsEnabled: true } rb)
        {
            rb.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            rb.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, rb));
        }
        Settle();
    }

    private void OnCaptureLost(object sender, MouseEventArgs e)
    {
        if (!_pressed) return;
        _pressed = false;
        Settle();
    }
}

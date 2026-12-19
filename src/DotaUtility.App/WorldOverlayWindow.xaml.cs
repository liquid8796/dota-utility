using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using DotaUtility.App.Services;
using DotaUtility.Domain;
using DotaUtility.Dota2;

namespace DotaUtility.App;

public partial class WorldOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x0000_0020L;
    private const long WsExToolWindow = 0x0000_0080L;
    private const long WsExNoActivate = 0x0800_0000L;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const double DpiBaseline = 96d;

    // 20% smaller icon size (matches 22.4 DIP minimap icon, scaled slightly for 3D world readability: 32 * 0.8 = 25.6 DIP)
    private const double HeroScreenIconSizeDip = 25.6d;
    // 3mm physical height in WPF DIPs (3 * 96 / 25.4 = 11.34 DIP) with 88:64 Dota 2 shop icon aspect ratio (15.59 x 11.34 DIP)
    private const double WardScreenIconHeightDip = 3d * (96d / 25.4d);
    private const double WardScreenIconWidthDip = WardScreenIconHeightDip * (88d / 64d);
    private const double TeleportWidgetWidthDip = 180d;
    private const double TeleportWidgetHeightDip = 160d;
    // Ground origin inside TeleportWidget sits at Y = 128 DIPs (near the center of the bottom portal ring)
    private const double TeleportGroundOriginYDip = 128d;
    private const float HeroTorsoHeightOffset = 75f;

    private const int MaxHeroSlots = 12;
    private const int MaxTeleportSlots = 10;
    private const int MaxWardSlots = 16;
    private const int WardCircleSegments = 72;

    private static readonly nint HwndTopmost = new(-1);
    private static readonly Brush HeroBadgeFillBrush = new SolidColorBrush(Color.FromArgb(185, 16, 20, 32));
    private static readonly Brush HeroRingBrush = new SolidColorBrush(Color.FromArgb(235, 255, 68, 92));
    private static readonly Brush FallbackFillBrush = new SolidColorBrush(Color.FromArgb(230, 210, 36, 60));
    private static readonly Brush WhiteBrush = new SolidColorBrush(Color.FromRgb(255, 255, 255));
    private static readonly Brush TpGoldBrush = new SolidColorBrush(Color.FromArgb(245, 255, 216, 102));
    private static readonly Brush TpCyanBrush = new SolidColorBrush(Color.FromArgb(250, 88, 242, 255));
    private static readonly Brush TpSourceTagBgBrush = new SolidColorBrush(Color.FromArgb(215, 42, 30, 10));
    private static readonly Brush TpDestTagBgBrush = new SolidColorBrush(Color.FromArgb(215, 10, 34, 48));
    private static readonly Brush ObserverRangeYellowBrush = new SolidColorBrush(Color.FromArgb(240, 255, 221, 56));
    private static readonly Brush SentryRangeBlueBrush = new SolidColorBrush(Color.FromArgb(240, 56, 182, 255));

    private readonly DotaMinimapIconProvider _iconProvider;
    private readonly HeroScreenSlot[] _heroSlots = new HeroScreenSlot[MaxHeroSlots];
    private readonly TeleportScreenSlot[] _teleportSlots = new TeleportScreenSlot[MaxTeleportSlots];
    private readonly WardScreenSlot[] _wardSlots = new WardScreenSlot[MaxWardSlots];

    private nint _handle;
    private nint _lastDotaWindowHandle;
    private double _cachedScale = 1d;
    private int _lastLeft = int.MinValue;
    private int _lastTop = int.MinValue;
    private int _lastPixelWidth;
    private int _lastPixelHeight;
    private bool _isShown;

    public WorldOverlayWindow(DotaMinimapIconProvider? iconProvider = null)
    {
        InitializeComponent();
        _iconProvider = iconProvider ?? new DotaMinimapIconProvider();

        for (var i = 0; i < MaxWardSlots; i++)
        {
            var slot = CreateWardScreenSlot();
            WorldCanvas.Children.Add(slot.RangePath);
            _wardSlots[i] = slot;
        }

        for (var i = 0; i < MaxWardSlots; i++)
        {
            WorldCanvas.Children.Add(_wardSlots[i].IconContainer);
        }

        for (var i = 0; i < MaxTeleportSlots; i++)
        {
            var slot = CreateTeleportScreenSlot();
            WorldCanvas.Children.Add(slot.Container);
            _teleportSlots[i] = slot;
        }

        for (var i = 0; i < MaxHeroSlots; i++)
        {
            var slot = CreateHeroScreenSlot();
            WorldCanvas.Children.Add(slot.Container);
            _heroSlots[i] = slot;
        }
    }

    public void InitializeOverlay()
    {
        if (_handle != 0)
        {
            return;
        }

        _handle = new WindowInteropHelper(this).EnsureHandle();
        var extendedStyle = NativeMethods.GetWindowLongPtr(_handle, GwlExStyle).ToInt64();
        _ = NativeMethods.SetWindowLongPtr(
            _handle,
            GwlExStyle,
            new nint(extendedStyle | WsExTransparent | WsExToolWindow | WsExNoActivate));
        HideOverlay();
    }

    public void UpdateWorldOverlay(
        int? processId,
        nint dotaWindowHandle,
        int clientScreenLeft,
        int clientScreenTop,
        int clientPixelWidth,
        int clientPixelHeight,
        in Matrix4x4 viewMatrix,
        IReadOnlyList<EnemyHeroMinimapMarker>? enemyHeroes,
        IReadOnlyList<EnemyHeroTeleportMarker>? enemyTeleports,
        bool showEnemyHeroes,
        bool showEnemyTeleports,
        IReadOnlyList<EnemyWardMarker>? enemyWards = null,
        bool showEnemyWards = false)
    {
        InitializeOverlay();

        if (clientPixelWidth <= 0 || clientPixelHeight <= 0 || (!showEnemyHeroes && !showEnemyTeleports && !showEnemyWards))
        {
            HideOverlay();
            return;
        }

        if (dotaWindowHandle != _lastDotaWindowHandle)
        {
            var dpi = NativeMethods.GetDpiForWindow(dotaWindowHandle);
            _cachedScale = dpi > 0 ? dpi / DpiBaseline : 1d;
            _lastDotaWindowHandle = dotaWindowHandle;
        }

        var scale = _cachedScale;
        var visibleHeroCount = 0;

        if (showEnemyHeroes && enemyHeroes is { Count: > 0 })
        {
            for (var i = 0; i < enemyHeroes.Count && visibleHeroCount < MaxHeroSlots; i++)
            {
                var marker = enemyHeroes[i];
                // Only show enemy hero icons on screen when they are NOT visible to our team (in Fog of War).
                if (marker.IsVisibleToLocalTeam)
                {
                    continue;
                }

                var worldPos = new Vector3(marker.WorldX, marker.WorldY, marker.WorldZ + HeroTorsoHeightOffset);
                if (!DotaHeroScreenProjector.TryProjectWorldPoint(
                        worldPos,
                        viewMatrix,
                        clientPixelWidth,
                        clientPixelHeight,
                        out var screenPoint))
                {
                    continue;
                }

                var dipX = (screenPoint.X / scale) - (HeroScreenIconSizeDip / 2d);
                var dipY = (screenPoint.Y / scale) - (HeroScreenIconSizeDip / 2d);

                var slot = _heroSlots[visibleHeroCount++];
                Canvas.SetLeft(slot.Container, dipX);
                Canvas.SetTop(slot.Container, dipY);

                if (!string.Equals(slot.CurrentHeroName, marker.HeroName, StringComparison.OrdinalIgnoreCase))
                {
                    slot.CurrentHeroName = marker.HeroName;
                    if (_iconProvider.TryGetHeroIcon(marker.HeroName, processId, out var heroIcon) && heroIcon is not null)
                    {
                        slot.IconImage.Source = heroIcon;
                        slot.IconImage.Visibility = Visibility.Visible;
                        slot.FallbackLabel.Visibility = Visibility.Collapsed;
                        slot.Ring.Fill = HeroBadgeFillBrush;
                    }
                    else
                    {
                        slot.IconImage.Source = null;
                        slot.IconImage.Visibility = Visibility.Collapsed;
                        slot.FallbackLabel.Text = FormatFallbackShortTag(marker.HeroName);
                        slot.FallbackLabel.Visibility = Visibility.Visible;
                        slot.Ring.Fill = FallbackFillBrush;
                    }
                }

                if (slot.Container.Visibility != Visibility.Visible)
                {
                    slot.Container.Visibility = Visibility.Visible;
                }
            }
        }

        for (var i = visibleHeroCount; i < MaxHeroSlots; i++)
        {
            if (_heroSlots[i].Container.Visibility != Visibility.Collapsed)
            {
                _heroSlots[i].Container.Visibility = Visibility.Collapsed;
            }
        }

        var visibleTpCount = 0;
        if (showEnemyTeleports && enemyTeleports is { Count: > 0 })
        {
            for (var i = 0; i < enemyTeleports.Count && visibleTpCount < MaxTeleportSlots; i++)
            {
                var tp = enemyTeleports[i];
                var worldPos = new Vector3(tp.WorldX, tp.WorldY, tp.WorldZ);
                if (!DotaHeroScreenProjector.TryProjectWorldPoint(
                        worldPos,
                        viewMatrix,
                        clientPixelWidth,
                        clientPixelHeight,
                        out var screenPoint))
                {
                    continue;
                }

                var dipX = (screenPoint.X / scale) - (TeleportWidgetWidthDip / 2d);
                var dipY = (screenPoint.Y / scale) - TeleportGroundOriginYDip;

                var tpSlot = _teleportSlots[visibleTpCount++];
                Canvas.SetLeft(tpSlot.Container, dipX);
                Canvas.SetTop(tpSlot.Container, dipY);

                tpSlot.OuterGroundRing.Stroke = tp.IsDestination ? TpCyanBrush : TpGoldBrush;
                tpSlot.InnerGroundRing.Stroke = tp.IsDestination ? TpGoldBrush : TpCyanBrush;
                tpSlot.CrownRing.Stroke = tp.IsDestination ? TpCyanBrush : TpGoldBrush;
                tpSlot.TagBorder.Background = tp.IsDestination ? TpDestTagBgBrush : TpSourceTagBgBrush;
                tpSlot.TagBorder.BorderBrush = tp.IsDestination ? TpCyanBrush : TpGoldBrush;
                tpSlot.TagText.Text = tp.IsDestination ? "TP END" : "TP START";
                tpSlot.TagText.Foreground = tp.IsDestination ? TpCyanBrush : TpGoldBrush;

                if (!string.Equals(tpSlot.CurrentHeroName, tp.HeroName, StringComparison.OrdinalIgnoreCase))
                {
                    tpSlot.CurrentHeroName = tp.HeroName;
                    if (!string.IsNullOrWhiteSpace(tp.HeroName)
                        && _iconProvider.TryGetHeroIcon(tp.HeroName, processId, out var tpHeroIcon)
                        && tpHeroIcon is not null)
                    {
                        tpSlot.HeroIcon.Source = tpHeroIcon;
                        tpSlot.HeroIcon.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        tpSlot.HeroIcon.Source = null;
                        tpSlot.HeroIcon.Visibility = Visibility.Collapsed;
                    }
                }

                if (tpSlot.Container.Visibility != Visibility.Visible)
                {
                    tpSlot.Container.Visibility = Visibility.Visible;
                }
            }
        }

        for (var i = visibleTpCount; i < MaxTeleportSlots; i++)
        {
            if (_teleportSlots[i].Container.Visibility != Visibility.Collapsed)
            {
                _teleportSlots[i].Container.Visibility = Visibility.Collapsed;
            }
        }

        var visibleWardCount = 0;
        if (showEnemyWards && enemyWards is { Count: > 0 })
        {
            for (var i = 0; i < enemyWards.Count && visibleWardCount < MaxWardSlots; i++)
            {
                var ward = enemyWards[i];
                var wardOrigin = new Vector3(ward.WorldX, ward.WorldY, ward.WorldZ);
                var hasOriginOnScreen = DotaHeroScreenProjector.TryProjectWorldPoint(
                    wardOrigin,
                    viewMatrix,
                    clientPixelWidth,
                    clientPixelHeight,
                    out var originScreenPoint);

                var radius = ward.Radius > 100f
                    ? ward.Radius
                    : (ward.IsSentry ? 1050f : 1600f);

                var rangeGeometry = BuildWardRangeGeometry(
                    wardOrigin,
                    radius,
                    in viewMatrix,
                    clientPixelWidth,
                    clientPixelHeight,
                    scale);

                if (!hasOriginOnScreen && rangeGeometry is null)
                {
                    continue;
                }

                var wardSlot = _wardSlots[visibleWardCount++];
                var strokeBrush = ward.IsSentry ? SentryRangeBlueBrush : ObserverRangeYellowBrush;

                if (rangeGeometry is not null)
                {
                    wardSlot.RangePath.Data = rangeGeometry;
                    wardSlot.RangePath.Stroke = strokeBrush;
                    if (wardSlot.RangePath.Visibility != Visibility.Visible)
                    {
                        wardSlot.RangePath.Visibility = Visibility.Visible;
                    }
                }
                else if (wardSlot.RangePath.Visibility != Visibility.Collapsed)
                {
                    wardSlot.RangePath.Visibility = Visibility.Collapsed;
                }

                if (hasOriginOnScreen)
                {
                    var dipX = (originScreenPoint.X / scale) - (WardScreenIconWidthDip / 2d);
                    var dipY = (originScreenPoint.Y / scale) - (WardScreenIconHeightDip / 2d);
                    Canvas.SetLeft(wardSlot.IconContainer, dipX);
                    Canvas.SetTop(wardSlot.IconContainer, dipY);

                    if (wardSlot.IsSentry != ward.IsSentry || wardSlot.IconImage.Source is null)
                    {
                        wardSlot.IsSentry = ward.IsSentry;
                        wardSlot.IconContainer.BorderBrush = strokeBrush;
                        if (_iconProvider.TryGetWardShopIcon(ward.IsSentry, processId, out var wardIcon) && wardIcon is not null)
                        {
                            wardSlot.IconImage.Source = wardIcon;
                        }
                    }

                    if (wardSlot.IconContainer.Visibility != Visibility.Visible)
                    {
                        wardSlot.IconContainer.Visibility = Visibility.Visible;
                    }
                }
                else if (wardSlot.IconContainer.Visibility != Visibility.Collapsed)
                {
                    wardSlot.IconContainer.Visibility = Visibility.Collapsed;
                }
            }
        }

        for (var i = visibleWardCount; i < MaxWardSlots; i++)
        {
            if (_wardSlots[i].RangePath.Visibility != Visibility.Collapsed)
            {
                _wardSlots[i].RangePath.Visibility = Visibility.Collapsed;
            }

            if (_wardSlots[i].IconContainer.Visibility != Visibility.Collapsed)
            {
                _wardSlots[i].IconContainer.Visibility = Visibility.Collapsed;
            }
        }

        if (visibleHeroCount == 0 && visibleTpCount == 0 && visibleWardCount == 0)
        {
            HideOverlay();
            return;
        }

        if (!IsVisible)
        {
            Show();
            _isShown = false;
        }

        if (_isShown
            && clientPixelWidth == _lastPixelWidth
            && clientPixelHeight == _lastPixelHeight
            && Math.Abs(clientScreenLeft - _lastLeft) <= 1
            && Math.Abs(clientScreenTop - _lastTop) <= 1)
        {
            return;
        }

        var flags = !_isShown || clientPixelWidth != _lastPixelWidth || clientPixelHeight != _lastPixelHeight
            ? SwpNoActivate | SwpShowWindow | SwpNoOwnerZOrder
            : SwpNoActivate | SwpNoZOrder | SwpNoSize | SwpNoOwnerZOrder;

        _ = NativeMethods.SetWindowPos(
            _handle,
            HwndTopmost,
            clientScreenLeft,
            clientScreenTop,
            clientPixelWidth,
            clientPixelHeight,
            flags);

        _lastLeft = clientScreenLeft;
        _lastTop = clientScreenTop;
        _lastPixelWidth = clientPixelWidth;
        _lastPixelHeight = clientPixelHeight;
        _isShown = true;
    }

    public void HideOverlay()
    {
        _isShown = false;
        _lastLeft = int.MinValue;
        _lastTop = int.MinValue;
        if (IsVisible)
        {
            Hide();
        }
    }

    private static HeroScreenSlot CreateHeroScreenSlot()
    {
        var badge = new Grid
        {
            Width = HeroScreenIconSizeDip,
            Height = HeroScreenIconSizeDip,
            Visibility = Visibility.Collapsed,
        };

        var ring = new Ellipse
        {
            Width = HeroScreenIconSizeDip,
            Height = HeroScreenIconSizeDip,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Fill = HeroBadgeFillBrush,
            Stroke = HeroRingBrush,
            StrokeThickness = 1.6,
        };

        var iconImage = new Image
        {
            Width = HeroScreenIconSizeDip - 2d,
            Height = HeroScreenIconSizeDip - 2d,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        RenderOptions.SetBitmapScalingMode(iconImage, BitmapScalingMode.HighQuality);

        var fallbackLabel = new TextBlock
        {
            Text = string.Empty,
            FontSize = 7.5,
            FontWeight = FontWeights.Bold,
            Foreground = WhiteBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };

        badge.Children.Add(ring);
        badge.Children.Add(iconImage);
        badge.Children.Add(fallbackLabel);
        return new HeroScreenSlot(badge, ring, iconImage, fallbackLabel);
    }

    private static TeleportScreenSlot CreateTeleportScreenSlot()
    {
        var container = new Grid
        {
            Width = TeleportWidgetWidthDip,
            Height = TeleportWidgetHeightDip,
            Visibility = Visibility.Collapsed,
        };

        // 1. Vertical Town Portal Scroll Cylinder / Light Column
        var columnGradient = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 1.0),
            EndPoint = new Point(0.5, 0.0),
        };
        columnGradient.GradientStops.Add(new GradientStop(Color.FromArgb(115, 64, 236, 255), 0.0));
        columnGradient.GradientStops.Add(new GradientStop(Color.FromArgb(80, 255, 212, 92), 0.25));
        columnGradient.GradientStops.Add(new GradientStop(Color.FromArgb(40, 44, 200, 255), 0.65));
        columnGradient.GradientStops.Add(new GradientStop(Color.FromArgb(0, 24, 140, 255), 1.0));
        columnGradient.Freeze();

        var verticalColumn = new Border
        {
            Width = 104d,
            Height = 122d,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 26),
            CornerRadius = new CornerRadius(52, 52, 20, 20),
            Background = columnGradient,
        };
        container.Children.Add(verticalColumn);

        // 2. Vertical Teleport Light Beams
        var beamGradient = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 1.0),
            EndPoint = new Point(0.5, 0.0),
        };
        beamGradient.GradientStops.Add(new GradientStop(Color.FromArgb(245, 255, 244, 170), 0.0));
        beamGradient.GradientStops.Add(new GradientStop(Color.FromArgb(190, 92, 242, 255), 0.55));
        beamGradient.GradientStops.Add(new GradientStop(Color.FromArgb(0, 92, 242, 255), 1.0));
        beamGradient.Freeze();

        double[] beamOffsets = [-38d, -18d, 0d, 18d, 38d];
        foreach (var offset in beamOffsets)
        {
            var beam = new Rectangle
            {
                Width = offset == 0d ? 4.5d : 3d,
                Height = offset == 0d ? 124d : 108d,
                RadiusX = 1.5,
                RadiusY = 1.5,
                Fill = beamGradient,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(offset * 2d, 0, 0, 28),
            };
            container.Children.Add(beam);
        }

        // 3. Upper Portal Swirl Crown Ring
        var crownRing = new Ellipse
        {
            Width = 106d,
            Height = 42d,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 26, 0, 0),
            Stroke = TpCyanBrush,
            StrokeThickness = 1.8,
            StrokeDashArray = new DoubleCollection([5.0, 3.0]),
        };
        container.Children.Add(crownRing);

        // 4. Ground Town Portal Scroll Vortex Rings (at Y = 128 DIPs)
        var groundGlow = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
        };
        groundGlow.GradientStops.Add(new GradientStop(Color.FromArgb(95, 255, 238, 150), 0.0));
        groundGlow.GradientStops.Add(new GradientStop(Color.FromArgb(75, 56, 230, 255), 0.55));
        groundGlow.GradientStops.Add(new GradientStop(Color.FromArgb(0, 20, 120, 255), 1.0));
        groundGlow.Freeze();

        var outerGroundRing = new Ellipse
        {
            Width = 168d,
            Height = 68d,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Fill = groundGlow,
            Stroke = TpGoldBrush,
            StrokeThickness = 2.4,
        };
        container.Children.Add(outerGroundRing);

        var innerGroundRing = new Ellipse
        {
            Width = 144d,
            Height = 56d,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 6),
            Fill = Brushes.Transparent,
            Stroke = TpCyanBrush,
            StrokeThickness = 2.2,
            StrokeDashArray = new DoubleCollection([4.5, 2.2]),
        };
        container.Children.Add(innerGroundRing);

        var coreGroundRing = new Ellipse
        {
            Width = 96d,
            Height = 38d,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 15),
            Fill = new SolidColorBrush(Color.FromArgb(48, 100, 244, 255)),
            Stroke = WhiteBrush,
            StrokeThickness = 1.8,
        };
        container.Children.Add(coreGroundRing);

        // 5. Center Hero Icon + TP START / TP END Badge inside the portal column
        var badgeStack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 20),
        };

        var heroIcon = new Image
        {
            Width = HeroScreenIconSizeDip,
            Height = HeroScreenIconSizeDip,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        RenderOptions.SetBitmapScalingMode(heroIcon, BitmapScalingMode.HighQuality);

        var tagBorder = new Border
        {
            Background = TpSourceTagBgBrush,
            BorderBrush = TpGoldBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(5, 1.5, 5, 1.5),
            Margin = new Thickness(0, 2, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        var tagText = new TextBlock
        {
            Text = "TP START",
            FontSize = 8.5,
            FontWeight = FontWeights.ExtraBold,
            Foreground = TpGoldBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        tagBorder.Child = tagText;

        badgeStack.Children.Add(heroIcon);
        badgeStack.Children.Add(tagBorder);
        container.Children.Add(badgeStack);

        return new TeleportScreenSlot(
            container,
            outerGroundRing,
            innerGroundRing,
            crownRing,
            heroIcon,
            tagBorder,
            tagText);
    }

    private static WardScreenSlot CreateWardScreenSlot()
    {
        var rangePath = new Path
        {
            Stroke = ObserverRangeYellowBrush,
            StrokeThickness = 2.0,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };

        var iconContainer = new Border
        {
            Width = WardScreenIconWidthDip,
            Height = WardScreenIconHeightDip,
            CornerRadius = new CornerRadius(1.2),
            BorderThickness = new Thickness(0.9),
            BorderBrush = ObserverRangeYellowBrush,
            Background = Brushes.Transparent,
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
            Visibility = Visibility.Collapsed,
        };

        var iconImage = new Image
        {
            Width = WardScreenIconWidthDip,
            Height = WardScreenIconHeightDip,
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        RenderOptions.SetBitmapScalingMode(iconImage, BitmapScalingMode.HighQuality);

        iconContainer.Child = iconImage;
        return new WardScreenSlot(rangePath, iconContainer, iconImage);
    }

    private static StreamGeometry? BuildWardRangeGeometry(
        Vector3 wardOrigin,
        float radius,
        in Matrix4x4 viewMatrix,
        int clientPixelWidth,
        int clientPixelHeight,
        double scale)
    {
        var dipWidth = clientPixelWidth / scale;
        var dipHeight = clientPixelHeight / scale;
        var marginDip = 256d;

        Span<Point> projected = stackalloc Point[WardCircleSegments + 1];
        Span<bool> valid = stackalloc bool[WardCircleSegments + 1];
        var anyOnScreen = false;
        var validCount = 0;

        for (var s = 0; s <= WardCircleSegments; s++)
        {
            var angle = (s % WardCircleSegments) * (MathF.Tau / WardCircleSegments);
            var (sin, cos) = MathF.SinCos(angle);
            var worldPoint = new Vector3(
                wardOrigin.X + (radius * cos),
                wardOrigin.Y + (radius * sin),
                wardOrigin.Z);

            if (DotaHeroScreenProjector.TryProjectWorldPointUnclamped(
                    worldPoint,
                    viewMatrix,
                    clientPixelWidth,
                    clientPixelHeight,
                    out var screenPt))
            {
                var ptDip = new Point(screenPt.X / scale, screenPt.Y / scale);
                projected[s] = ptDip;
                valid[s] = true;
                validCount++;

                if (ptDip.X >= -marginDip
                    && ptDip.X <= dipWidth + marginDip
                    && ptDip.Y >= -marginDip
                    && ptDip.Y <= dipHeight + marginDip)
                {
                    anyOnScreen = true;
                }
            }
        }

        if (!anyOnScreen || validCount < 2)
        {
            return null;
        }

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            var inFigure = false;
            for (var s = 0; s <= WardCircleSegments; s++)
            {
                if (!valid[s])
                {
                    inFigure = false;
                    continue;
                }

                if (!inFigure)
                {
                    ctx.BeginFigure(projected[s], isFilled: false, isClosed: false);
                    inFigure = true;
                }
                else
                {
                    ctx.LineTo(projected[s], isStroked: true, isSmoothJoin: true);
                }
            }
        }

        geometry.Freeze();
        return geometry;
    }

    private static string FormatFallbackShortTag(string heroName)
    {
        const string Prefix = "npc_dota_hero_";
        var clean = heroName.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            ? heroName[Prefix.Length..]
            : heroName;
        clean = clean.Replace("_", string.Empty, StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(clean))
        {
            return "HERO";
        }

        return clean.Length <= 3 ? clean.ToUpperInvariant() : clean[..3].ToUpperInvariant();
    }

    private sealed class HeroScreenSlot(Grid container, Ellipse ring, Image iconImage, TextBlock fallbackLabel)
    {
        public Grid Container { get; } = container;
        public Ellipse Ring { get; } = ring;
        public Image IconImage { get; } = iconImage;
        public TextBlock FallbackLabel { get; } = fallbackLabel;
        public string? CurrentHeroName { get; set; }
    }

    private sealed class TeleportScreenSlot(
        Grid container,
        Ellipse outerGroundRing,
        Ellipse innerGroundRing,
        Ellipse crownRing,
        Image heroIcon,
        Border tagBorder,
        TextBlock tagText)
    {
        public Grid Container { get; } = container;
        public Ellipse OuterGroundRing { get; } = outerGroundRing;
        public Ellipse InnerGroundRing { get; } = innerGroundRing;
        public Ellipse CrownRing { get; } = crownRing;
        public Image HeroIcon { get; } = heroIcon;
        public Border TagBorder { get; } = tagBorder;
        public TextBlock TagText { get; } = tagText;
        public string? CurrentHeroName { get; set; }
    }

    private sealed class WardScreenSlot(Path rangePath, Border iconContainer, Image iconImage)
    {
        public Path RangePath { get; } = rangePath;
        public Border IconContainer { get; } = iconContainer;
        public Image IconImage { get; } = iconImage;
        public bool? IsSentry { get; set; }
    }

    private static partial class NativeMethods
    {
        [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        internal static partial nint GetWindowLongPtr(nint windowHandle, int index);

        [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        internal static partial nint SetWindowLongPtr(nint windowHandle, int index, nint newValue);

        [LibraryImport("user32.dll")]
        internal static partial uint GetDpiForWindow(nint windowHandle);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool SetWindowPos(
            nint windowHandle,
            nint insertAfter,
            int x,
            int y,
            int width,
            int height,
            uint flags);
    }
}

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using DotaUtility.App.Services;
using DotaUtility.Domain;

namespace DotaUtility.App;

public partial class MinimapOverlayWindow : Window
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

    // Dota 2 7.33+ expanded map world bounds (verified from CDOTA_Hud_Minimap + CFoW: -9472..+9472)
    private const float WorldMin = -9472f;
    private const float WorldSpan = 18944f;
    private const double MinimapCanvasSizeDip = 244d;
    // CDOTA_Hud_Minimap CPanel2D is 260x260 with left=-8, top=828 at 1080p (visible 244x244 flush at bottom-left)
    private const double MinimapPanelSpanDip = 260d;
    private const double MinimapPanelInsetDip = 8d;
    // Reduced by 20% from 28.0 DIP -> 22.4 DIP
    private const double MarkerSizeDip = 22.4d;
    private const double TeleportMarkerSizeDip = 28d;
    // 1mm physical height in WPF DIPs (96 / 25.4 = 3.78 DIP) with 88:64 Dota 2 shop icon aspect ratio (5.20 x 3.78 DIP)
    private const double WardMarkerHeightDip = 96d / 25.4d;
    private const double WardMarkerWidthDip = WardMarkerHeightDip * (88d / 64d);
    private const int MaxMarkers = 12;
    private const int MaxTeleportMarkers = 10;
    private const int MaxTeleportLines = 5;
    private const int MaxWardMarkers = 16;

    private static readonly nint HwndTopmost = new(-1);
    private static readonly Brush FallbackFillBrush = new SolidColorBrush(Color.FromArgb(230, 210, 36, 60));
    private static readonly Brush EnemyRingBrush = new SolidColorBrush(Color.FromArgb(235, 255, 62, 88));
    private static readonly Brush FogEnemyRingBrush = new SolidColorBrush(Color.FromArgb(205, 255, 110, 132));
    private static readonly Brush TeleportSourceRingBrush = new SolidColorBrush(Color.FromArgb(245, 255, 214, 92));
    private static readonly Brush TeleportDestRingBrush = new SolidColorBrush(Color.FromArgb(250, 82, 242, 255));
    private static readonly Brush TeleportFillBrush = new SolidColorBrush(Color.FromArgb(72, 44, 218, 255));
    private static readonly Brush TeleportLineShadowBrush = new SolidColorBrush(Color.FromArgb(195, 8, 22, 34));
    private static readonly Brush TeleportLineStrokeBrush = new SolidColorBrush(Color.FromArgb(245, 92, 242, 255));
    private static readonly Brush ObserverWardBorderBrush = new SolidColorBrush(Color.FromArgb(245, 255, 221, 56));
    private static readonly Brush SentryWardBorderBrush = new SolidColorBrush(Color.FromArgb(245, 56, 182, 255));
    private static readonly Brush TextForegroundBrush = new SolidColorBrush(Color.FromRgb(255, 255, 255));

    private readonly DotaMinimapIconProvider _iconProvider;
    private readonly MarkerSlot[] _slots = new MarkerSlot[MaxMarkers];
    private readonly TeleportLineMinimapSlot[] _teleportLineSlots = new TeleportLineMinimapSlot[MaxTeleportLines];
    private readonly TeleportMinimapSlot[] _teleportSlots = new TeleportMinimapSlot[MaxTeleportMarkers];
    private readonly WardMinimapSlot[] _wardSlots = new WardMinimapSlot[MaxWardMarkers];
    private nint _handle;
    private int _lastLeft = int.MinValue;
    private int _lastTop = int.MinValue;
    private int _lastPixelSize;
    private bool _isShown;

    public MinimapOverlayWindow(DotaMinimapIconProvider? iconProvider = null)
    {
        InitializeComponent();
        _iconProvider = iconProvider ?? new DotaMinimapIconProvider();

        for (var i = 0; i < MaxTeleportLines; i++)
        {
            var shadowLine = new Line
            {
                Stroke = TeleportLineShadowBrush,
                StrokeThickness = 3.4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
            };

            var mainLine = new Line
            {
                Stroke = TeleportLineStrokeBrush,
                StrokeThickness = 1.9,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
            };

            MinimapCanvas.Children.Add(shadowLine);
            MinimapCanvas.Children.Add(mainLine);
            _teleportLineSlots[i] = new TeleportLineMinimapSlot(shadowLine, mainLine);
        }

        for (var i = 0; i < MaxTeleportMarkers; i++)
        {
            var tpContainer = new Grid
            {
                Width = TeleportMarkerSizeDip,
                Height = TeleportMarkerSizeDip,
                Visibility = Visibility.Collapsed,
            };

            var outerPortalRing = new Ellipse
            {
                Width = TeleportMarkerSizeDip,
                Height = TeleportMarkerSizeDip,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Fill = TeleportFillBrush,
                Stroke = TeleportDestRingBrush,
                StrokeThickness = 2.0,
                StrokeDashArray = new DoubleCollection([3.0, 1.5]),
            };

            var innerPortalRing = new Ellipse
            {
                Width = TeleportMarkerSizeDip - 6d,
                Height = TeleportMarkerSizeDip - 6d,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Fill = Brushes.Transparent,
                Stroke = TeleportSourceRingBrush,
                StrokeThickness = 1.4,
            };

            var tpHeroIcon = new Image
            {
                Width = MarkerSizeDip - 4d,
                Height = MarkerSizeDip - 4d,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
            };
            RenderOptions.SetBitmapScalingMode(tpHeroIcon, BitmapScalingMode.HighQuality);

            var tpLabel = new TextBlock
            {
                Text = "TP",
                FontSize = 7.0,
                FontWeight = FontWeights.ExtraBold,
                Foreground = TextForegroundBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            tpContainer.Children.Add(outerPortalRing);
            tpContainer.Children.Add(innerPortalRing);
            tpContainer.Children.Add(tpHeroIcon);
            tpContainer.Children.Add(tpLabel);
            MinimapCanvas.Children.Add(tpContainer);
            _teleportSlots[i] = new TeleportMinimapSlot(tpContainer, outerPortalRing, innerPortalRing, tpHeroIcon, tpLabel);
        }

        for (var i = 0; i < MaxMarkers; i++)
        {
            var badge = new Grid
            {
                Width = MarkerSizeDip,
                Height = MarkerSizeDip,
                Visibility = Visibility.Collapsed,
            };

            var ring = new Ellipse
            {
                Width = MarkerSizeDip - 1.5d,
                Height = MarkerSizeDip - 1.5d,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Fill = Brushes.Transparent,
                Stroke = EnemyRingBrush,
                StrokeThickness = 1.4,
            };

            var iconImage = new Image
            {
                Width = MarkerSizeDip,
                Height = MarkerSizeDip,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            RenderOptions.SetBitmapScalingMode(iconImage, BitmapScalingMode.HighQuality);

            var fallbackLabel = new TextBlock
            {
                Text = string.Empty,
                FontSize = 6.5,
                FontWeight = FontWeights.Bold,
                Foreground = TextForegroundBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
            };

            badge.Children.Add(ring);
            badge.Children.Add(iconImage);
            badge.Children.Add(fallbackLabel);
            MinimapCanvas.Children.Add(badge);
            _slots[i] = new MarkerSlot(badge, ring, iconImage, fallbackLabel);
        }

        for (var i = 0; i < MaxWardMarkers; i++)
        {
            var wardContainer = new Border
            {
                Width = WardMarkerWidthDip,
                Height = WardMarkerHeightDip,
                CornerRadius = new CornerRadius(0.6),
                BorderThickness = new Thickness(0.5),
                BorderBrush = ObserverWardBorderBrush,
                Background = Brushes.Transparent,
                UseLayoutRounding = false,
                SnapsToDevicePixels = false,
                Visibility = Visibility.Collapsed,
            };

            var wardImage = new Image
            {
                Width = WardMarkerWidthDip,
                Height = WardMarkerHeightDip,
                Stretch = Stretch.Fill,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            RenderOptions.SetBitmapScalingMode(wardImage, BitmapScalingMode.HighQuality);

            wardContainer.Child = wardImage;
            MinimapCanvas.Children.Add(wardContainer);
            _wardSlots[i] = new WardMinimapSlot(wardContainer, wardImage);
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

    public void ShowMarkers(
        int? processId,
        int clientScreenLeft,
        int clientScreenTop,
        int clientPixelWidth,
        int clientPixelHeight,
        IReadOnlyList<EnemyHeroMinimapMarker> markers,
        IReadOnlyList<EnemyHeroTeleportMarker>? teleports = null,
        bool showEnemyHeroes = true,
        bool showEnemyTeleports = false,
        IReadOnlyList<EnemyWardMarker>? wards = null,
        bool showEnemyWards = false)
    {
        InitializeOverlay();

        if (clientPixelWidth <= 0 || clientPixelHeight <= 0)
        {
            HideOverlay();
            return;
        }

        // Only show enemy heroes that are NOT currently visible to our team (hidden in Fog of War).
        var hiddenHeroCount = 0;
        if (showEnemyHeroes)
        {
            for (var i = 0; i < markers.Count && hiddenHeroCount < MaxMarkers; i++)
            {
                var marker = markers[i];
                if (marker.IsVisibleToLocalTeam)
                {
                    continue;
                }

                var slot = _slots[hiddenHeroCount++];
                var (centerX, centerY) = WorldToMinimapCanvas(marker.WorldX, marker.WorldY, MarkerSizeDip);
                Canvas.SetLeft(slot.Container, centerX - (MarkerSizeDip / 2d));
                Canvas.SetTop(slot.Container, centerY - (MarkerSizeDip / 2d));

                if (!string.Equals(slot.CurrentHeroName, marker.HeroName, StringComparison.OrdinalIgnoreCase))
                {
                    slot.CurrentHeroName = marker.HeroName;
                    if (_iconProvider.TryGetHeroIcon(marker.HeroName, processId, out var heroIcon) && heroIcon is not null)
                    {
                        slot.IconImage.Source = heroIcon;
                        slot.IconImage.Visibility = Visibility.Visible;
                        slot.FallbackLabel.Visibility = Visibility.Collapsed;
                        slot.Ring.Fill = Brushes.Transparent;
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

                slot.Ring.Stroke = marker.IsLive ? EnemyRingBrush : FogEnemyRingBrush;
                slot.Container.Opacity = marker.IsLive ? 0.96 : 0.85;

                if (slot.Container.Visibility != Visibility.Visible)
                {
                    slot.Container.Visibility = Visibility.Visible;
                }
            }
        }

        for (var i = hiddenHeroCount; i < MaxMarkers; i++)
        {
            if (_slots[i].Container.Visibility != Visibility.Collapsed)
            {
                _slots[i].Container.Visibility = Visibility.Collapsed;
            }
        }

        var tpCount = 0;
        var tpLineCount = 0;
        if (showEnemyTeleports && teleports is { Count: > 0 })
        {
            Span<bool> matchedSources = stackalloc bool[teleports.Count];

            for (var i = 0; i < teleports.Count && tpCount < MaxTeleportMarkers; i++)
            {
                var tp = teleports[i];
                var tpSlot = _teleportSlots[tpCount++];
                var (centerX, centerY) = WorldToMinimapCanvas(tp.WorldX, tp.WorldY, TeleportMarkerSizeDip);
                Canvas.SetLeft(tpSlot.Container, centerX - (TeleportMarkerSizeDip / 2d));
                Canvas.SetTop(tpSlot.Container, centerY - (TeleportMarkerSizeDip / 2d));

                tpSlot.OuterRing.Stroke = tp.IsDestination ? TeleportDestRingBrush : TeleportSourceRingBrush;
                tpSlot.InnerRing.Stroke = tp.IsDestination ? TeleportSourceRingBrush : TeleportDestRingBrush;

                if (!string.Equals(tpSlot.CurrentHeroName, tp.HeroName, StringComparison.OrdinalIgnoreCase))
                {
                    tpSlot.CurrentHeroName = tp.HeroName;
                    if (!string.IsNullOrWhiteSpace(tp.HeroName)
                        && _iconProvider.TryGetHeroIcon(tp.HeroName, processId, out var tpIcon)
                        && tpIcon is not null)
                    {
                        tpSlot.HeroIcon.Source = tpIcon;
                        tpSlot.HeroIcon.Visibility = Visibility.Visible;
                        tpSlot.Label.Visibility = Visibility.Collapsed;
                    }
                    else
                    {
                        tpSlot.HeroIcon.Source = null;
                        tpSlot.HeroIcon.Visibility = Visibility.Collapsed;
                        tpSlot.Label.Text = tp.IsDestination ? "TO" : "TP";
                        tpSlot.Label.Visibility = Visibility.Visible;
                    }
                }
                else if (tpSlot.HeroIcon.Visibility != Visibility.Visible)
                {
                    tpSlot.Label.Text = tp.IsDestination ? "TO" : "TP";
                }

                if (tpSlot.Container.Visibility != Visibility.Visible)
                {
                    tpSlot.Container.Visibility = Visibility.Visible;
                }

                if (tp.IsDestination && tpLineCount < MaxTeleportLines)
                {
                    var matchedSrcIndex = -1;
                    if (!string.IsNullOrWhiteSpace(tp.HeroName))
                    {
                        for (var s = 0; s < teleports.Count; s++)
                        {
                            if (!matchedSources[s]
                                && !teleports[s].IsDestination
                                && string.Equals(teleports[s].HeroName, tp.HeroName, StringComparison.OrdinalIgnoreCase))
                            {
                                matchedSrcIndex = s;
                                break;
                            }
                        }
                    }

                    if (matchedSrcIndex < 0)
                    {
                        for (var s = 0; s < teleports.Count; s++)
                        {
                            if (!matchedSources[s] && !teleports[s].IsDestination)
                            {
                                matchedSrcIndex = s;
                                break;
                            }
                        }
                    }

                    var hasSrcCoords = false;
                    float srcWorldX = 0f;
                    float srcWorldY = 0f;

                    if (matchedSrcIndex >= 0)
                    {
                        matchedSources[matchedSrcIndex] = true;
                        srcWorldX = teleports[matchedSrcIndex].WorldX;
                        srcWorldY = teleports[matchedSrcIndex].WorldY;
                        hasSrcCoords = true;
                    }
                    else if (!string.IsNullOrWhiteSpace(tp.HeroName))
                    {
                        for (var h = 0; h < markers.Count; h++)
                        {
                            if (string.Equals(markers[h].HeroName, tp.HeroName, StringComparison.OrdinalIgnoreCase))
                            {
                                srcWorldX = markers[h].WorldX;
                                srcWorldY = markers[h].WorldY;
                                hasSrcCoords = true;
                                break;
                            }
                        }
                    }

                    if (hasSrcCoords)
                    {
                        var (srcCenterX, srcCenterY) = WorldToMinimapCanvas(srcWorldX, srcWorldY, TeleportMarkerSizeDip);
                        var lineSlot = _teleportLineSlots[tpLineCount++];
                        lineSlot.ShadowLine.X1 = srcCenterX;
                        lineSlot.ShadowLine.Y1 = srcCenterY;
                        lineSlot.ShadowLine.X2 = centerX;
                        lineSlot.ShadowLine.Y2 = centerY;
                        lineSlot.MainLine.X1 = srcCenterX;
                        lineSlot.MainLine.Y1 = srcCenterY;
                        lineSlot.MainLine.X2 = centerX;
                        lineSlot.MainLine.Y2 = centerY;

                        if (lineSlot.ShadowLine.Visibility != Visibility.Visible)
                        {
                            lineSlot.ShadowLine.Visibility = Visibility.Visible;
                            lineSlot.MainLine.Visibility = Visibility.Visible;
                        }
                    }
                }
            }
        }

        for (var i = tpCount; i < MaxTeleportMarkers; i++)
        {
            if (_teleportSlots[i].Container.Visibility != Visibility.Collapsed)
            {
                _teleportSlots[i].Container.Visibility = Visibility.Collapsed;
            }
        }

        for (var i = tpLineCount; i < MaxTeleportLines; i++)
        {
            if (_teleportLineSlots[i].ShadowLine.Visibility != Visibility.Collapsed)
            {
                _teleportLineSlots[i].ShadowLine.Visibility = Visibility.Collapsed;
                _teleportLineSlots[i].MainLine.Visibility = Visibility.Collapsed;
            }
        }

        var wardCount = 0;
        if (showEnemyWards && wards is { Count: > 0 })
        {
            for (var i = 0; i < wards.Count && wardCount < MaxWardMarkers; i++)
            {
                var ward = wards[i];
                var wardSlot = _wardSlots[wardCount++];
                var (centerX, centerY) = WorldToExactMinimapCanvas(ward.WorldX, ward.WorldY);
                Canvas.SetLeft(wardSlot.Container, centerX - (WardMarkerWidthDip / 2d));
                Canvas.SetTop(wardSlot.Container, centerY - (WardMarkerHeightDip / 2d));

                if (wardSlot.IsSentry != ward.IsSentry || wardSlot.IconImage.Source is null)
                {
                    wardSlot.IsSentry = ward.IsSentry;
                    wardSlot.Container.BorderBrush = ward.IsSentry ? SentryWardBorderBrush : ObserverWardBorderBrush;
                    if (_iconProvider.TryGetWardShopIcon(ward.IsSentry, processId, out var wardIcon) && wardIcon is not null)
                    {
                        wardSlot.IconImage.Source = wardIcon;
                    }
                }

                if (wardSlot.Container.Visibility != Visibility.Visible)
                {
                    wardSlot.Container.Visibility = Visibility.Visible;
                }
            }
        }

        for (var i = wardCount; i < MaxWardMarkers; i++)
        {
            if (_wardSlots[i].Container.Visibility != Visibility.Collapsed)
            {
                _wardSlots[i].Container.Visibility = Visibility.Collapsed;
            }
        }

        if (hiddenHeroCount == 0 && tpCount == 0 && wardCount == 0)
        {
            HideOverlay();
            return;
        }

        var hudScale = clientPixelHeight / 1080d;
        var pixelSize = Math.Max(64, (int)Math.Round(MinimapCanvasSizeDip * hudScale));
        // Dota 2 HUD places the 244x244 visible minimap square flush at bottom-left (0 margin).
        var left = clientScreenLeft;
        var top = clientScreenTop + clientPixelHeight - pixelSize;

        if (!IsVisible)
        {
            Show();
            _isShown = false;
        }

        if (_isShown
            && pixelSize == _lastPixelSize
            && Math.Abs(left - _lastLeft) <= 1
            && Math.Abs(top - _lastTop) <= 1)
        {
            return;
        }

        var flags = !_isShown || pixelSize != _lastPixelSize
            ? SwpNoActivate | SwpShowWindow | SwpNoOwnerZOrder
            : SwpNoActivate | SwpNoZOrder | SwpNoSize | SwpNoOwnerZOrder;

        _ = NativeMethods.SetWindowPos(
            _handle,
            HwndTopmost,
            left,
            top,
            pixelSize,
            pixelSize,
            flags);

        _lastLeft = left;
        _lastTop = top;
        _lastPixelSize = pixelSize;
        _isShown = true;
    }

    private static (double CenterX, double CenterY) WorldToMinimapCanvas(float worldX, float worldY, double markerSizeDip)
    {
        var u = Math.Clamp((worldX - WorldMin) / WorldSpan, 0f, 1f);
        var v = 1f - Math.Clamp((worldY - WorldMin) / WorldSpan, 0f, 1f);
        var halfMarker = markerSizeDip / 2d;
        var centerX = Math.Clamp((u * MinimapPanelSpanDip) - MinimapPanelInsetDip, halfMarker, MinimapCanvasSizeDip - halfMarker);
        var centerY = Math.Clamp((v * MinimapPanelSpanDip) - MinimapPanelInsetDip, halfMarker, MinimapCanvasSizeDip - halfMarker);
        return (centerX, centerY);
    }

    private static (double CenterX, double CenterY) WorldToExactMinimapCanvas(float worldX, float worldY)
    {
        var u = Math.Clamp((worldX - WorldMin) / WorldSpan, 0f, 1f);
        var v = 1f - Math.Clamp((worldY - WorldMin) / WorldSpan, 0f, 1f);
        var centerX = Math.Clamp((u * MinimapPanelSpanDip) - MinimapPanelInsetDip, 0d, MinimapCanvasSizeDip);
        var centerY = Math.Clamp((v * MinimapPanelSpanDip) - MinimapPanelInsetDip, 0d, MinimapCanvasSizeDip);
        return (centerX, centerY);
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

    private sealed class MarkerSlot(Grid container, Ellipse ring, Image iconImage, TextBlock fallbackLabel)
    {
        public Grid Container { get; } = container;
        public Ellipse Ring { get; } = ring;
        public Image IconImage { get; } = iconImage;
        public TextBlock FallbackLabel { get; } = fallbackLabel;
        public string? CurrentHeroName { get; set; }
    }

    private sealed class TeleportLineMinimapSlot(Line shadowLine, Line mainLine)
    {
        public Line ShadowLine { get; } = shadowLine;
        public Line MainLine { get; } = mainLine;
    }

    private sealed class TeleportMinimapSlot(
        Grid container,
        Ellipse outerRing,
        Ellipse innerRing,
        Image heroIcon,
        TextBlock label)
    {
        public Grid Container { get; } = container;
        public Ellipse OuterRing { get; } = outerRing;
        public Ellipse InnerRing { get; } = innerRing;
        public Image HeroIcon { get; } = heroIcon;
        public TextBlock Label { get; } = label;
        public string? CurrentHeroName { get; set; }
    }

    private sealed class WardMinimapSlot(Border container, Image iconImage)
    {
        public Border Container { get; } = container;
        public Image IconImage { get; } = iconImage;
        public bool? IsSentry { get; set; }
    }

    private static partial class NativeMethods
    {
        [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        internal static partial nint GetWindowLongPtr(nint windowHandle, int index);

        [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        internal static partial nint SetWindowLongPtr(nint windowHandle, int index, nint newValue);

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

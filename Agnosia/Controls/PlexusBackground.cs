using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Agnosia.Controls;

public sealed class PlexusBackground : Control
{
    private const int DefaultParticleCount = 42;
    private const double DefaultConnectionDistance = 92;
    private const double DefaultNodeRadius = 2;
    private const double DefaultLineBrightness = 1.0;
    private const double DefaultNodeBrightness = 1.0;
    private const int MinimumParticleCount = 24;
    private const double MinimumParticleSpeed = 3;
    private const double MaximumParticleSpeed = 10;
    private const double EdgeOpacityFloor = 0.32;

    private static readonly Color DefaultLineColor = Color.Parse("#7AFF253A");
    private static readonly Color DefaultNodeColor = Color.Parse("#E6FF5663");
    private static readonly Color DefaultGlowColor = Color.Parse("#30FF253A");
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(66);

    public static readonly StyledProperty<IBrush?> LineBrushProperty =
        AvaloniaProperty.Register<PlexusBackground, IBrush?>(nameof(LineBrush));

    public static readonly StyledProperty<IBrush?> NodeBrushProperty =
        AvaloniaProperty.Register<PlexusBackground, IBrush?>(nameof(NodeBrush));

    public static readonly StyledProperty<IBrush?> GlowBrushProperty =
        AvaloniaProperty.Register<PlexusBackground, IBrush?>(nameof(GlowBrush));

    public static readonly StyledProperty<int> ParticleCountProperty =
        AvaloniaProperty.Register<PlexusBackground, int>(nameof(ParticleCount), DefaultParticleCount);

    public static readonly StyledProperty<double> ConnectionDistanceProperty =
        AvaloniaProperty.Register<PlexusBackground, double>(nameof(ConnectionDistance), DefaultConnectionDistance);

    public static readonly StyledProperty<double> NodeRadiusProperty =
        AvaloniaProperty.Register<PlexusBackground, double>(nameof(NodeRadius), DefaultNodeRadius);

    public static readonly StyledProperty<double> LineBrightnessProperty =
        AvaloniaProperty.Register<PlexusBackground, double>(nameof(LineBrightness), DefaultLineBrightness);

    public static readonly StyledProperty<double> NodeBrightnessProperty =
        AvaloniaProperty.Register<PlexusBackground, double>(nameof(NodeBrightness), DefaultNodeBrightness);

    private readonly DispatcherTimer _animationTimer;
    private readonly List<PlexusNode> _nodes = [];
    private RenderBrushCacheKey? _renderBrushCacheKey;
    private Pen? _linePen;
    private IBrush? _glowRenderBrush;
    private IBrush? _nodeRenderBrush;
    private long _lastFrameTimestamp;
    private Size _surfaceSize;
    private bool _isAttached;

    static PlexusBackground()
    {
        AffectsRender<PlexusBackground>(
            LineBrushProperty,
            NodeBrushProperty,
            GlowBrushProperty,
            ConnectionDistanceProperty,
            NodeRadiusProperty,
            LineBrightnessProperty,
            NodeBrightnessProperty);
    }

    public PlexusBackground()
    {
        ClipToBounds = true;
        IsHitTestVisible = false;

        _animationTimer = new DispatcherTimer
        {
            Interval = FrameInterval
        };
        _animationTimer.Tick += OnAnimationFrame;

        AttachedToVisualTree += (_, _) =>
        {
            _isAttached = true;
            Agnosia.Infrastructure.UiAnimationState.Changed += UpdateTimerState;
            _lastFrameTimestamp = Stopwatch.GetTimestamp();
            EnsureNodes(_nodes.Count == 0);
            UpdateTimerState();
        };

        DetachedFromVisualTree += (_, _) =>
        {
            _isAttached = false;
            Agnosia.Infrastructure.UiAnimationState.Changed -= UpdateTimerState;
            _animationTimer.Stop();
        };
    }

    public IBrush? LineBrush
    {
        get => GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    public IBrush? NodeBrush
    {
        get => GetValue(NodeBrushProperty);
        set => SetValue(NodeBrushProperty, value);
    }

    public IBrush? GlowBrush
    {
        get => GetValue(GlowBrushProperty);
        set => SetValue(GlowBrushProperty, value);
    }

    public int ParticleCount
    {
        get => GetValue(ParticleCountProperty);
        set => SetValue(ParticleCountProperty, value);
    }

    public double ConnectionDistance
    {
        get => GetValue(ConnectionDistanceProperty);
        set => SetValue(ConnectionDistanceProperty, value);
    }

    public double NodeRadius
    {
        get => GetValue(NodeRadiusProperty);
        set => SetValue(NodeRadiusProperty, value);
    }

    public double LineBrightness
    {
        get => GetValue(LineBrightnessProperty);
        set => SetValue(LineBrightnessProperty, value);
    }

    public double NodeBrightness
    {
        get => GetValue(NodeBrightnessProperty);
        set => SetValue(NodeBrightnessProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == BoundsProperty)
        {
            ResizeNodes(Bounds.Size);
            UpdateTimerState();
            return;
        }

        if (change.Property == IsVisibleProperty)
        {
            UpdateTimerState();
            return;
        }

        if (change.Property == ParticleCountProperty) EnsureNodes(true);

        if (change.Property == LineBrushProperty
            || change.Property == NodeBrushProperty
            || change.Property == GlowBrushProperty
            || change.Property == LineBrightnessProperty
            || change.Property == NodeBrightnessProperty)
            _renderBrushCacheKey = null;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        if (_nodes.Count == 0 || Bounds.Width <= 1 || Bounds.Height <= 1) return;

        var lineColor = ResolveColor(LineBrush, DefaultLineColor);
        var nodeColor = ResolveColor(NodeBrush, DefaultNodeColor);
        var glowColor = ResolveColor(GlowBrush, DefaultGlowColor);
        var connectionDistance = Math.Max(20, ConnectionDistance);
        var nodeRadius = Math.Max(0.8, NodeRadius);
        var lineBrightness = Math.Clamp(LineBrightness, 0, 4);
        var nodeBrightness = Math.Clamp(NodeBrightness, 0, 4);
        EnsureRenderBrushes(lineColor, nodeColor, glowColor, lineBrightness, nodeBrightness);
        var bounds = Bounds.Size;
        var nodeCount = _nodes.Count;
        var connectionDistanceSquared = connectionDistance * connectionDistance;
        var linePen = _linePen;
        var glowBrush = _glowRenderBrush;
        var nodeBrush = _nodeRenderBrush;
        if (linePen is null || glowBrush is null || nodeBrush is null) return;

        for (var index = 0; index < nodeCount; index++)
        {
            var source = _nodes[index];

            for (var otherIndex = index + 1; otherIndex < nodeCount; otherIndex++)
            {
                var target = _nodes[otherIndex];
                var deltaX = source.Position.X - target.Position.X;
                var deltaY = source.Position.Y - target.Position.Y;
                var distanceSquared = deltaX * deltaX + deltaY * deltaY;
                if (distanceSquared > connectionDistanceSquared) continue;

                var distance = Math.Sqrt(distanceSquared);
                var distanceFactor = 1 - distance / connectionDistance;
                var edgeFactor = GetEdgeFactor((source.Position.Y + target.Position.Y) * 0.5, bounds.Height);
                var opacity = Math.Clamp(Math.Pow(distanceFactor, 1.35) * edgeFactor * 0.9, 0, 1);
                using (context.PushOpacity(opacity))
                {
                    context.DrawLine(linePen, source.Position, target.Position);
                }
            }
        }

        foreach (var node in _nodes)
        {
            var pulse = 0.5 + Math.Sin(node.Phase) * 0.5;
            var edgeFactor = GetEdgeFactor(node.Position.Y, bounds.Height);
            var glowRadius = nodeRadius * (2.6 + pulse * 0.7);
            var dotRadius = nodeRadius + pulse * 0.45;
            var glowOpacity = Math.Clamp((0.24 + pulse * 0.18) * edgeFactor, 0, 1);
            var dotOpacity = Math.Clamp((0.72 + pulse * 0.24) * edgeFactor, 0, 1);

            using (context.PushOpacity(glowOpacity))
            {
                context.DrawEllipse(
                    glowBrush,
                    null,
                    node.Position,
                    glowRadius,
                    glowRadius);
            }

            using (context.PushOpacity(dotOpacity))
            {
                context.DrawEllipse(
                    nodeBrush,
                    null,
                    node.Position,
                    dotRadius,
                    dotRadius);
            }
        }
    }

    private void OnAnimationFrame(object? sender, EventArgs e)
    {
        if (!CanAnimate())
        {
            _animationTimer.Stop();
            return;
        }

        EnsureNodes();

        if (_nodes.Count == 0 || Bounds.Width <= 1 || Bounds.Height <= 1) return;

        var now = Stopwatch.GetTimestamp();
        var elapsedSeconds = Math.Clamp(Stopwatch.GetElapsedTime(_lastFrameTimestamp, now).TotalSeconds, 0.01, 0.05);
        _lastFrameTimestamp = now;

        var width = Bounds.Width;
        var height = Bounds.Height;
        foreach (var node in _nodes)
        {
            var nextPosition = node.Position + node.Velocity * elapsedSeconds;

            if (nextPosition.X <= 0 || nextPosition.X >= width)
            {
                node.Velocity = new Vector(-node.Velocity.X, node.Velocity.Y);
                nextPosition = new Point(Math.Clamp(nextPosition.X, 0, width), nextPosition.Y);
            }

            if (nextPosition.Y <= 0 || nextPosition.Y >= height)
            {
                node.Velocity = new Vector(node.Velocity.X, -node.Velocity.Y);
                nextPosition = new Point(nextPosition.X, Math.Clamp(nextPosition.Y, 0, height));
            }

            node.Position = nextPosition;
            node.Phase += elapsedSeconds * node.PulseSpeed;
        }

        InvalidateVisual();
    }

    private void UpdateTimerState()
    {
        if (!CanAnimate())
        {
            _animationTimer.Stop();
            return;
        }

        if (_animationTimer.IsEnabled) return;
        _lastFrameTimestamp = Stopwatch.GetTimestamp();
        _animationTimer.Start();
    }

    private bool CanAnimate()
    {
        return _isAttached && IsVisible && Agnosia.Infrastructure.UiAnimationState.IsActive
            && Bounds.Width > 1 && Bounds.Height > 1;
    }

    private void EnsureRenderBrushes(
        Color lineColor,
        Color nodeColor,
        Color glowColor,
        double lineBrightness,
        double nodeBrightness)
    {
        var cacheKey = new RenderBrushCacheKey(lineColor, nodeColor, glowColor, lineBrightness, nodeBrightness);
        if (_renderBrushCacheKey == cacheKey) return;

        _renderBrushCacheKey = cacheKey;
        _linePen = new Pen(new SolidColorBrush(ScaleColorBrightness(lineColor, lineBrightness)), 1.15);
        _glowRenderBrush = new SolidColorBrush(ScaleColorBrightness(glowColor, nodeBrightness));
        _nodeRenderBrush = new SolidColorBrush(ScaleColorBrightness(nodeColor, nodeBrightness));
    }

    private void EnsureNodes(bool forceReset = false)
    {
        if (Bounds.Width <= 1 || Bounds.Height <= 1) return;

        var particleCount = GetParticleCount();
        if (!forceReset && _nodes.Count == particleCount) return;

        _nodes.Clear();
        _surfaceSize = Bounds.Size;

        var random = Random.Shared;
        for (var index = 0; index < particleCount; index++)
        {
            var angle = random.NextDouble() * Math.Tau;
            var speed = MinimumParticleSpeed + random.NextDouble() * (MaximumParticleSpeed - MinimumParticleSpeed);
            var (sin, cos) = Math.SinCos(angle);
            _nodes.Add(new PlexusNode
            {
                Position = new Point(random.NextDouble() * Bounds.Width, random.NextDouble() * Bounds.Height),
                Velocity = new Vector(cos * speed, sin * speed),
                Phase = random.NextDouble() * Math.Tau,
                PulseSpeed = 0.7 + random.NextDouble() * 0.9
            });
        }

        _lastFrameTimestamp = Stopwatch.GetTimestamp();
        InvalidateVisual();
    }

    private void ResizeNodes(Size newSize)
    {
        if (newSize.Width <= 1 || newSize.Height <= 1) return;

        if (_nodes.Count != GetParticleCount() || _surfaceSize.Width <= 1 || _surfaceSize.Height <= 1)
        {
            _surfaceSize = newSize;
            EnsureNodes(true);
            return;
        }

        var scaleX = newSize.Width / _surfaceSize.Width;
        var scaleY = newSize.Height / _surfaceSize.Height;
        if (Math.Abs(scaleX - 1) <= 0.015 && Math.Abs(scaleY - 1) <= 0.015)
        {
            _surfaceSize = newSize;
            return;
        }

        foreach (var node in _nodes) node.Position = new Point(node.Position.X * scaleX, node.Position.Y * scaleY);

        _surfaceSize = newSize;
        InvalidateVisual();
    }

    private int GetParticleCount()
    {
        return Math.Max(MinimumParticleCount, ParticleCount);
    }

    private static double GetEdgeFactor(double y, double height)
    {
        if (height <= 1) return 1;

        var normalized = y / height;
        var centerDistance = Math.Abs((normalized - 0.5) * 2);
        return EdgeOpacityFloor + (1 - EdgeOpacityFloor) * centerDistance;
    }

    private static Color ResolveColor(IBrush? brush, Color fallback)
    {
        return brush is not ISolidColorBrush solidColorBrush 
            ? fallback 
            : ApplyOpacity(solidColorBrush.Color, solidColorBrush.Opacity);
    }

    private static Color ApplyOpacity(Color color, double opacity)
    {
        var alpha = (byte)Math.Clamp(Math.Round(color.A * opacity), 0, byte.MaxValue);
        return Color.FromArgb(alpha, color.R, color.G, color.B);
    }

    private static Color ScaleColorBrightness(Color color, double brightness)
    {
        var alpha = (byte)Math.Clamp(Math.Round(color.A * brightness), 0, byte.MaxValue);
        return Color.FromArgb(alpha, color.R, color.G, color.B);
    }

    private sealed class PlexusNode
    {
        public Point Position { get; set; }

        public Vector Velocity { get; set; }

        public double Phase { get; set; }

        public double PulseSpeed { get; set; }
    }

    private readonly record struct RenderBrushCacheKey(
        Color LineColor,
        Color NodeColor,
        Color GlowColor,
        double LineBrightness,
        double NodeBrightness);
}

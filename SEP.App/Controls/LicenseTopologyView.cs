using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using SEP.App.Models;

namespace SEP.App.Controls;

/// <summary>
/// Creative, zero-truncation interactive license topology viewport:
/// - Engineering dot-grid canvas with cursor-centered mouse-wheel zoom and drag-to-pan
/// - Auto-measured cards (never clips text)
/// - Visual Seat-Slot Dot Matrix on finite pools (literally see every occupied vs free seat)
/// - Colored user avatar badges + full host + explicit module point chips
/// - Floating bottom-left Inspector card on node click showing full untruncated details
/// </summary>
public sealed class LicenseTopologyView : Border
{
    public static readonly DependencyProperty GraphProperty = DependencyProperty.Register(
        nameof(Graph), typeof(LicenseTopologyGraph), typeof(LicenseTopologyView),
        new PropertyMetadata(null, OnGraphChanged));

    public LicenseTopologyGraph? Graph
    {
        get => (LicenseTopologyGraph?)GetValue(GraphProperty);
        set => SetValue(GraphProperty, value);
    }

    public event Action<LicenseTopologyNode?>? NodeSelected;
    public event Action<double>? ZoomChanged;

    private const double MinZoom = 0.30;
    private const double MaxZoom = 2.50;

    private readonly Grid _viewport = new() { ClipToBounds = true };
    private readonly Canvas _canvas = new()
    {
        Background = Brushes.Transparent,
        ClipToBounds = false,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
    };
    private readonly Border _inspectorCard = new()
    {
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(12, 0, 0, 12),
        Padding = new Thickness(14, 11, 14, 11),
        CornerRadius = new CornerRadius(12),
        BorderThickness = new Thickness(1),
        MaxWidth = 440,
        Visibility = Visibility.Collapsed,
    };

    private readonly ScaleTransform _scale = new(1.0, 1.0);
    private readonly TranslateTransform _translate = new(0.0, 0.0);

    private readonly Dictionary<string, FrameworkElement> _nodeVisuals = new(StringComparer.Ordinal);
    private readonly List<(LicenseTopologyEdge Edge, Path Path, FrameworkElement? Label, Ellipse? StartDot, Ellipse? EndDot)> _edgeVisuals = new();
    private string? _selectedNodeId;
    private bool _hasAutoFitted;

    private bool _isPanning;
    private Point _panOriginMouse;
    private double _panOriginX;
    private double _panOriginY;
    private bool _panMoved;

    private static readonly string[] ColumnHeaders =
    {
        "CONNECTION & SERVER",
        "SUITES / PARENT POOLS",
        "MODULES & SEAT MATRIX",
        "LIVE USERS & OCCUPIED POINTS",
    };

    private static readonly Color[] AvatarPalette =
    {
        Color.FromRgb(59, 130, 246),  // Blue
        Color.FromRgb(16, 185, 129),  // Emerald
        Color.FromRgb(245, 158, 11),  // Amber
        Color.FromRgb(139, 92, 246),  // Violet
        Color.FromRgb(236, 72, 153),  // Pink
        Color.FromRgb(20, 184, 166),  // Teal
        Color.FromRgb(249, 115, 22),  // Orange
        Color.FromRgb(99, 102, 241),  // Indigo
    };

    public double CurrentZoom => _scale.ScaleX;

    public LicenseTopologyView()
    {
        Background = Brushes.Transparent;
        ClipToBounds = true;

        var group = new TransformGroup();
        group.Children.Add(_scale);
        group.Children.Add(_translate);
        _canvas.RenderTransform = group;

        _viewport.Background = CreateDotGridBrush();
        _viewport.Children.Add(_canvas);
        _viewport.Children.Add(_inspectorCard);
        Child = _viewport;

        _viewport.PreviewMouseWheel += OnPreviewMouseWheel;
        _viewport.MouseLeftButtonDown += OnViewportMouseDown;
        _viewport.MouseMove += OnViewportMouseMove;
        _viewport.MouseLeftButtonUp += OnViewportMouseUp;
        _viewport.MouseDown += OnMiddleMouseDown;
        _viewport.MouseUp += OnMiddleMouseUp;
        SizeChanged += OnViewportSizeChanged;
    }

    private static DrawingBrush CreateDotGridBrush()
    {
        var group = new DrawingGroup();
        // Transparent 24x24 bounds keep the 1px dot at true size instead of stretching to fill the tile
        group.Children.Add(new GeometryDrawing
        {
            Brush = Brushes.Transparent,
            Geometry = new RectangleGeometry(new Rect(0, 0, 24, 24)),
        });
        group.Children.Add(new GeometryDrawing
        {
            Brush = new SolidColorBrush(Color.FromArgb(34, 148, 163, 184)),
            Geometry = new EllipseGeometry(new Point(12, 12), 1.0, 1.0),
        });
        return new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 24, 24),
            ViewportUnits = BrushMappingMode.Absolute,
        };
    }

    public void ZoomIn() => ZoomAroundViewportCenter(1.18);
    public void ZoomOut() => ZoomAroundViewportCenter(1.0 / 1.18);

    public void ResetZoom() => SetTransform(1.0, 20, 16);

    public void FitToView()
    {
        if (_canvas.Width <= 1 || _canvas.Height <= 1 || ActualWidth <= 40 || ActualHeight <= 40)
            return;

        double pad = 22;
        double sx = (ActualWidth - pad * 2) / _canvas.Width;
        double sy = (ActualHeight - pad * 2) / _canvas.Height;
        double zoom = Math.Max(MinZoom, Math.Min(1.0, Math.Min(sx, sy)));

        double tx = (ActualWidth - _canvas.Width * zoom) / 2.0;
        double ty = (ActualHeight - _canvas.Height * zoom) / 2.0;
        SetTransform(zoom, tx, Math.Max(12, ty));
    }

    private void ZoomAroundViewportCenter(double factor) =>
        ZoomAtPoint(new Point(ActualWidth / 2.0, ActualHeight / 2.0), factor);

    private void ZoomAtPoint(Point viewportPt, double factor)
    {
        double oldZoom = _scale.ScaleX;
        double newZoom = Math.Max(MinZoom, Math.Min(MaxZoom, oldZoom * factor));
        if (Math.Abs(newZoom - oldZoom) < 0.001) return;

        double canvasX = (viewportPt.X - _translate.X) / oldZoom;
        double canvasY = (viewportPt.Y - _translate.Y) / oldZoom;
        SetTransform(newZoom, viewportPt.X - canvasX * newZoom, viewportPt.Y - canvasY * newZoom);
    }

    private void SetTransform(double zoom, double tx, double ty)
    {
        _scale.ScaleX = zoom;
        _scale.ScaleY = zoom;
        _translate.X = tx;
        _translate.Y = ty;
        ZoomChanged?.Invoke(zoom);
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        ZoomAtPoint(e.GetPosition(_viewport), e.Delta > 0 ? 1.12 : (1.0 / 1.12));
    }

    private void OnViewportMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        BeginPan(e.GetPosition(_viewport));
    }

    private void OnMiddleMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        e.Handled = true;
        BeginPan(e.GetPosition(_viewport));
    }

    private void BeginPan(Point pos)
    {
        _isPanning = true;
        _panMoved = false;
        _panOriginMouse = pos;
        _panOriginX = _translate.X;
        _panOriginY = _translate.Y;
        _viewport.Cursor = Cursors.SizeAll;
        _viewport.CaptureMouse();
    }

    private void OnViewportMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning) return;
        Point pos = e.GetPosition(_viewport);
        double dx = pos.X - _panOriginMouse.X;
        double dy = pos.Y - _panOriginMouse.Y;
        if (Math.Abs(dx) > 3 || Math.Abs(dy) > 3) _panMoved = true;
        _translate.X = _panOriginX + dx;
        _translate.Y = _panOriginY + dy;
    }

    private void OnViewportMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning) return;
        EndPan();
        if (!_panMoved)
        {
            _selectedNodeId = null;
            ApplyHighlight();
            UpdateInspector(null);
            NodeSelected?.Invoke(null);
        }
    }

    private void OnMiddleMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && _isPanning) EndPan();
    }

    private void EndPan()
    {
        _isPanning = false;
        _viewport.Cursor = Cursors.Arrow;
        if (_viewport.IsMouseCaptured) _viewport.ReleaseMouseCapture();
    }

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_hasAutoFitted && _canvas.Width > 1 && ActualWidth > 100 && ActualHeight > 100)
        {
            _hasAutoFitted = true;
            FitToView();
        }
    }

    private static void OnGraphChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LicenseTopologyView view)
        {
            if (view._selectedNodeId != null &&
                (view.Graph?.Nodes.All(n => n.Id != view._selectedNodeId) ?? true))
            {
                view._selectedNodeId = null;
            }
            bool wasEmpty = e.OldValue == null;
            view.RenderGraph();
            if (wasEmpty || !view._hasAutoFitted)
            {
                view._hasAutoFitted = true;
                view.Dispatcher.BeginInvoke(new Action(view.FitToView));
            }
        }
    }

    private void RenderGraph()
    {
        _canvas.Children.Clear();
        _nodeVisuals.Clear();
        _edgeVisuals.Clear();

        var graph = Graph;
        if (graph == null || graph.Nodes.Count == 0)
        {
            _canvas.Width = 1000;
            _canvas.Height = 360;
            UpdateInspector(null);
            return;
        }

        // Generous world-space column widths; Column 3 (Live Users) uses a 2- or 3-column sub-grid
        // so 10-20 active users form a balanced landscape topology instead of one super-tall tower!
        const double padX = 36;
        const double padTop = 20;
        const double headerH = 28;
        const double bodyTopGap = 18;

        var columns = new List<LicenseTopologyNode>[4];
        for (int c = 0; c < 4; c++)
            columns[c] = graph.Nodes.Where(n => n.Column == c).ToList();

        int userCount = columns[3].Count;
        int userSubCols = userCount > 12 ? 3 : (userCount > 5 ? 2 : 1);
        const double userSubColGap = 16;
        const double userCardW = 286;
        double col3TotalW = userSubCols * userCardW + Math.Max(0, userSubCols - 1) * userSubColGap;

        double[] colWidths = { 268, 276, 286, col3TotalW };
        double[] colGaps = { 92, 100, 118 };

        double[] colX = new double[4];
        colX[0] = padX;
        colX[1] = colX[0] + colWidths[0] + colGaps[0];
        colX[2] = colX[1] + colWidths[1] + colGaps[1];
        colX[3] = colX[2] + colWidths[2] + colGaps[2];

        // Build and AUTO-MEASURE every card first so nothing ever clips!
        var builtCards = new Dictionary<string, Border>(StringComparer.Ordinal);
        var measuredHeights = new Dictionary<string, double>(StringComparer.Ordinal);

        for (int c = 0; c < 4; c++)
        {
            double cardW = c == 3 ? userCardW : colWidths[c];
            foreach (var node in columns[c])
            {
                Border card = c == 3
                    ? BuildUserConstellationCard(node, cardW)
                    : BuildPoolOrHubCard(node, cardW);

                card.Measure(new Size(cardW, double.PositiveInfinity));
                double h = Math.Ceiling(Math.Max(64, card.DesiredSize.Height));
                card.Height = h;
                builtCards[node.Id] = card;
                measuredHeights[node.Id] = h;
            }
        }

        double[] colGapsY = { 72, 24, 22, 14 };
        double[] colHeights = new double[4];
        double maxColH = 260;

        for (int c = 0; c < 3; c++)
        {
            var list = columns[c];
            if (list.Count == 0) continue;
            double h = list.Sum(n => measuredHeights[n.Id]) + Math.Max(0, list.Count - 1) * colGapsY[c];
            colHeights[c] = h;
            if (h > maxColH) maxColH = h;
        }

        // Compute multi-column sub-grid height for Column 3 (Live Users)
        int userRows = userCount == 0 ? 0 : (int)Math.Ceiling((double)userCount / userSubCols);
        double[] userRowHeights = new double[userRows];
        for (int r = 0; r < userRows; r++)
        {
            double rh = 0;
            for (int sc = 0; sc < userSubCols; sc++)
            {
                int idx = r * userSubCols + sc;
                if (idx < userCount) rh = Math.Max(rh, measuredHeights[columns[3][idx].Id]);
            }
            userRowHeights[r] = rh;
        }
        colHeights[3] = userRows == 0 ? 0 : userRowHeights.Sum() + Math.Max(0, userRows - 1) * colGapsY[3];
        if (colHeights[3] > maxColH) maxColH = colHeights[3];

        double bodyTop = padTop + headerH + bodyTopGap;
        _canvas.Width = colX[3] + colWidths[3] + padX;
        _canvas.Height = bodyTop + maxColH + 44;

        // Column headers
        for (int c = 0; c < 4; c++)
        {
            var hdrRow = new StackPanel { Orientation = Orientation.Horizontal, Width = colWidths[c] };
            hdrRow.Children.Add(new TextBlock
            {
                Text = $"{c + 1} · {ColumnHeaders[c]}",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = GetBrush("SepText3Brush", Brushes.Gray),
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (columns[c].Count > 0 && c > 0)
            {
                hdrRow.Children.Add(new Border
                {
                    Background = GetBrush("SepFillBrush", Brushes.Transparent),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(7, 1.5, 7, 1.5),
                    Margin = new Thickness(8, 0, 0, 0),
                    Child = new TextBlock
                    {
                        Text = columns[c].Count.ToString(),
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = GetBrush("SepText2Brush", Brushes.LightGray),
                    },
                });
            }
            Canvas.SetLeft(hdrRow, colX[c] + 4);
            Canvas.SetTop(hdrRow, padTop);
            _canvas.Children.Add(hdrRow);
        }

        // Compute centered node rectangles for Columns 0..2
        var nodeRects = new Dictionary<string, Rect>(StringComparer.Ordinal);
        for (int c = 0; c < 3; c++)
        {
            var list = columns[c];
            if (list.Count == 0) continue;
            double y = bodyTop + Math.Max(0, (maxColH - colHeights[c]) / 2.0);
            foreach (var n in list)
            {
                double h = measuredHeights[n.Id];
                nodeRects[n.Id] = new Rect(colX[c], y, colWidths[c], h);
                y += h + colGapsY[c];
            }
        }

        // Compute balanced sub-grid rectangles for Column 3 (Live Users)
        if (userCount > 0)
        {
            double y = bodyTop + Math.Max(0, (maxColH - colHeights[3]) / 2.0);
            for (int r = 0; r < userRows; r++)
            {
                for (int sc = 0; sc < userSubCols; sc++)
                {
                    int idx = r * userSubCols + sc;
                    if (idx >= userCount) break;
                    var n = columns[3][idx];
                    double x = colX[3] + sc * (userCardW + userSubColGap);
                    double h = measuredHeights[n.Id];
                    nodeRects[n.Id] = new Rect(x, y, userCardW, h);
                }
                y += userRowHeights[r] + colGapsY[3];
            }
        }

        var outgoingBySource = graph.Edges
            .Where(e => nodeRects.ContainsKey(e.FromId) && nodeRects.ContainsKey(e.ToId) &&
                        Math.Abs(nodeRects[e.FromId].Left - nodeRects[e.ToId].Left) >= 1)
            .GroupBy(e => e.FromId)
            .ToDictionary(g => g.Key, g => g.OrderBy(e => nodeRects[e.ToId].Top).ToList(), StringComparer.Ordinal);

        var incomingByTarget = graph.Edges
            .Where(e => nodeRects.ContainsKey(e.FromId) && nodeRects.ContainsKey(e.ToId) &&
                        Math.Abs(nodeRects[e.FromId].Left - nodeRects[e.ToId].Left) >= 1)
            .GroupBy(e => e.ToId)
            .ToDictionary(g => g.Key, g => g.OrderBy(e => nodeRects[e.FromId].Top).ToList(), StringComparer.Ordinal);

        // Draw smooth flow ribbons behind cards
        foreach (var edge in graph.Edges)
        {
            if (!nodeRects.TryGetValue(edge.FromId, out var fromRect) ||
                !nodeRects.TryGetValue(edge.ToId, out var toRect))
                continue;

            bool sameCol = Math.Abs(fromRect.Left - toRect.Left) < 1;
            Point p1, p2, c1, c2;

            if (sameCol)
            {
                p1 = new Point(fromRect.Left + fromRect.Width / 2.0, fromRect.Bottom);
                p2 = new Point(toRect.Left + toRect.Width / 2.0, toRect.Top);
                double midY = (p1.Y + p2.Y) / 2.0;
                c1 = new Point(p1.X, midY);
                c2 = new Point(p2.X, midY);
            }
            else
            {
                double y1 = fromRect.Top + fromRect.Height / 2.0;
                if (outgoingBySource.TryGetValue(edge.FromId, out var outSibs) && outSibs.Count > 1)
                {
                    int rank = outSibs.IndexOf(edge);
                    double spread = Math.Min(64.0, fromRect.Height * 0.54);
                    double frac = (double)rank / (outSibs.Count - 1) - 0.5;
                    y1 += frac * spread;
                }

                double y2 = toRect.Top + toRect.Height / 2.0;
                if (incomingByTarget.TryGetValue(edge.ToId, out var inSibs) && inSibs.Count > 1)
                {
                    int rank = inSibs.IndexOf(edge);
                    double spread = Math.Min(42.0, toRect.Height * 0.44);
                    double frac = (double)rank / (inSibs.Count - 1) - 0.5;
                    y2 += frac * spread;
                }

                p1 = new Point(fromRect.Right, y1);
                p2 = new Point(toRect.Left, y2);
                double dx = Math.Max(46, (p2.X - p1.X) * 0.52);
                c1 = new Point(p1.X + dx, p1.Y);
                c2 = new Point(p2.X - dx, p2.Y);
            }

            Brush edgeBrush = ResolveToneBrush(edge.Tone, isEdge: true);
            var fig = new PathFigure { StartPoint = p1, IsClosed = false };
            fig.Segments.Add(new BezierSegment(c1, c2, p2, isStroked: true));
            var geom = new PathGeometry();
            geom.Figures.Add(fig);

            var path = new Path
            {
                Data = geom,
                Stroke = edgeBrush,
                StrokeThickness = edge.SeatCount > 1 ? 2.6 : (edge.Tone is "Active" or "Ok" or "Warn" or "Fail" ? 1.85 : 1.15),
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Opacity = edge.Tone == "Idle" ? 0.25 : (sameCol ? 0.90 : 0.50),
                IsHitTestVisible = false,
            };
            if (edge.Tone == "Fail")
                path.StrokeDashArray = new DoubleCollection { 4, 3 };

            _canvas.Children.Add(path);

            Ellipse startDot = CreatePortSocket(p1, edgeBrush);
            Ellipse endDot = CreatePortSocket(p2, edgeBrush);

            FrameworkElement? labelEl = null;
            if (!string.IsNullOrWhiteSpace(edge.Label))
            {
                double t = sameCol ? 0.5 : 0.80;
                Point pt = EvalCubicBezier(p1, c1, c2, p2, t);
                var pill = new Border
                {
                    Background = GetBrush("SepCardBrush", Brushes.DimGray),
                    BorderBrush = edgeBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(sameCol ? 10 : 6, sameCol ? 3 : 1.5, sameCol ? 10 : 6, sameCol ? 3 : 1.5),
                    IsHitTestVisible = false,
                    Child = new TextBlock
                    {
                        Text = edge.Label,
                        FontSize = sameCol ? 10.5 : 10,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = ResolveToneBrush(edge.Tone, isEdge: false),
                    },
                };
                pill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(pill, pt.X - pill.DesiredSize.Width / 2.0);
                Canvas.SetTop(pill, pt.Y - pill.DesiredSize.Height / 2.0);
                _canvas.Children.Add(pill);
                labelEl = pill;
            }

            _edgeVisuals.Add((edge, path, labelEl, startDot, endDot));
        }

        // Place cards on canvas
        foreach (var node in graph.Nodes)
        {
            if (!nodeRects.TryGetValue(node.Id, out var rect) || !builtCards.TryGetValue(node.Id, out var card)) continue;
            Canvas.SetLeft(card, rect.Left);
            Canvas.SetTop(card, rect.Top);
            _canvas.Children.Add(card);
            _nodeVisuals[node.Id] = card;
        }

        // Place port sockets on top of card borders
        foreach (var (_, _, _, sDot, eDot) in _edgeVisuals)
        {
            if (sDot != null) _canvas.Children.Add(sDot);
            if (eDot != null) _canvas.Children.Add(eDot);
        }

        ApplyHighlight();
        var selNode = _selectedNodeId == null ? null : graph.Nodes.FirstOrDefault(n => n.Id == _selectedNodeId);
        UpdateInspector(selNode);
    }

    private Border BuildPoolOrHubCard(LicenseTopologyNode node, double width)
    {
        Brush accent = ResolveToneBrush(node.Tone, isEdge: false);
        var card = CreateBaseCard(node, width, accent, new Thickness(15, 12, 15, 12));

        var stack = new StackPanel();

        // Top row: status dot + wrapped title + badge
        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dot = new Ellipse
        {
            Width = 8.5,
            Height = 8.5,
            Fill = accent,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        Grid.SetColumn(dot, 0);
        topRow.Children.Add(dot);

        var title = new TextBlock
        {
            Text = node.Title,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("SepTextBrush", Brushes.White),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(title, 1);
        topRow.Children.Add(title);

        if (!string.IsNullOrWhiteSpace(node.BadgeText))
        {
            var badge = new Border
            {
                Background = GetBrush("SepFillBrush", Brushes.Transparent),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock
                {
                    Text = node.BadgeText,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = accent,
                },
            };
            Grid.SetColumn(badge, 2);
            topRow.Children.Add(badge);
        }
        stack.Children.Add(topRow);

        // Subtitle (never truncated!)
        if (!string.IsNullOrWhiteSpace(node.Subtitle))
        {
            stack.Children.Add(new TextBlock
            {
                Text = node.Subtitle,
                FontSize = 11.5,
                Foreground = GetBrush("SepText2Brush", Brushes.LightGray),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(16.5, 4, 0, 0),
            });
        }

        // Creative Visual Seat-Slot Dot Matrix for finite pools (e.g., 24 seats -> 24 crisp lit/unlit seat dots!)
        if (node.TotalSeats > 0 && node.TotalSeats <= 64)
        {
            var matrix = new WrapPanel { Margin = new Thickness(16.5, 9, 0, 2) };
            Brush emptyFill = GetBrush("SepFillBrush", Brushes.Transparent);
            Brush emptyBorder = GetBrush("SepBorderStrongBrush", Brushes.Gray);
            for (int i = 0; i < node.TotalSeats; i++)
            {
                bool occupied = i < node.InUseSeats;
                matrix.Children.Add(new Border
                {
                    Width = 9,
                    Height = 9,
                    CornerRadius = new CornerRadius(2.5),
                    Margin = new Thickness(0, 0, 3.5, 3.5),
                    Background = occupied ? accent : emptyFill,
                    BorderBrush = occupied ? accent : emptyBorder,
                    BorderThickness = new Thickness(occupied ? 0 : 0.8),
                    Opacity = occupied ? 0.95 : 0.55,
                });
            }
            stack.Children.Add(matrix);
        }

        // Explicit chips (e.g., Server dual-port pills: UDP 4545 RMS · 12ms | TCP 4546 RULES · 2ms)
        if (node.PointChips.Count > 0)
        {
            var chipWrap = new WrapPanel { Margin = new Thickness(16.5, 8, 0, 0) };
            foreach (string chipText in node.PointChips)
            {
                bool isErr = chipText.Contains("BLOCKED", StringComparison.OrdinalIgnoreCase) ||
                             chipText.Contains("OFFLINE", StringComparison.OrdinalIgnoreCase) ||
                             chipText.Contains("CLOSED", StringComparison.OrdinalIgnoreCase);
                Brush chipAccent = isErr ? GetBrush("SepDangerBrush", Brushes.IndianRed) : accent;
                chipWrap.Children.Add(new Border
                {
                    Background = GetBrush("SepFillBrush", Brushes.Transparent),
                    BorderBrush = chipAccent,
                    BorderThickness = new Thickness(0.9),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(7, 2.5, 7, 2.5),
                    Margin = new Thickness(0, 0, 6, 4),
                    Child = new TextBlock
                    {
                        Text = chipText,
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = GetBrush("SepTextBrush", Brushes.White),
                    },
                });
            }
            stack.Children.Add(chipWrap);
        }

        // Bottom meta caption (seats summary / free count — full text, never clipped!)
        if (!string.IsNullOrWhiteSpace(node.Meta) && node.PointChips.Count == 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = node.Meta,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = GetBrush("SepText2Brush", Brushes.LightGray),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(16.5, 6, 0, 0),
            });
        }

        card.Child = stack;
        AttachCardInteraction(card, node);
        return card;
    }

    private Border BuildUserConstellationCard(LicenseTopologyNode node, double width)
    {
        Brush accent = ResolveToneBrush(node.Tone, isEdge: false);
        var card = CreateBaseCard(node, width, accent, new Thickness(13, 10, 13, 10));

        var root = new StackPanel();

        // Top row: colored avatar circle + full User & Host + duration/seat pill
        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var avatarColor = PickAvatarColor(node.Title);
        var avatar = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(15),
            Background = new SolidColorBrush(avatarColor),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Child = new TextBlock
            {
                Text = GetInitials(node.Title),
                FontSize = 11.5,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        Grid.SetColumn(avatar, 0);
        top.Children.Add(avatar);

        var idStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        idStack.Children.Add(new TextBlock
        {
            Text = node.Title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("SepTextBrush", Brushes.White),
            TextWrapping = TextWrapping.Wrap,
        });
        if (!string.IsNullOrWhiteSpace(node.Subtitle))
        {
            idStack.Children.Add(new TextBlock
            {
                Text = node.Subtitle,
                FontSize = 11,
                Foreground = GetBrush("SepText3Brush", Brushes.Gray),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 1, 0, 0),
            });
        }
        Grid.SetColumn(idStack, 1);
        top.Children.Add(idStack);

        if (!string.IsNullOrWhiteSpace(node.BadgeText))
        {
            var badge = new Border
            {
                Background = GetBrush("SepFillBrush", Brushes.Transparent),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock
                {
                    Text = node.BadgeText,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = accent,
                },
            };
            Grid.SetColumn(badge, 2);
            top.Children.Add(badge);
        }
        root.Children.Add(top);

        // Full unclipped Module Point Chips
        if (node.PointChips.Count > 0)
        {
            var wrap = new WrapPanel { Margin = new Thickness(40, 8, 0, 0) };
            foreach (string chipText in node.PointChips)
            {
                var chipContent = new StackPanel { Orientation = Orientation.Horizontal };
                chipContent.Children.Add(new Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Fill = accent,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 5, 0),
                });
                chipContent.Children.Add(new TextBlock
                {
                    Text = chipText,
                    FontSize = 11,
                    FontWeight = FontWeights.Medium,
                    Foreground = GetBrush("SepTextBrush", Brushes.White),
                    TextWrapping = TextWrapping.Wrap,
                });

                wrap.Children.Add(new Border
                {
                    Background = GetBrush("SepAccentSoftBrush", Brushes.Transparent),
                    BorderBrush = GetBrush("SepBorderBrush", Brushes.Gray),
                    BorderThickness = new Thickness(0.8),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(8, 2.5, 8, 2.5),
                    Margin = new Thickness(0, 0, 6, 4),
                    Child = chipContent,
                });
            }
            root.Children.Add(wrap);
        }

        if (!string.IsNullOrWhiteSpace(node.Meta))
        {
            root.Children.Add(new TextBlock
            {
                Text = node.Meta,
                FontSize = 10.5,
                Foreground = GetBrush("SepText3Brush", Brushes.Gray),
                Margin = new Thickness(40, 3, 0, 0),
            });
        }

        card.Child = root;
        AttachCardInteraction(card, node);
        return card;
    }

    private Border CreateBaseCard(LicenseTopologyNode node, double width, Brush accent, Thickness padding)
    {
        return new Border
        {
            Width = width,
            CornerRadius = new CornerRadius(14),
            Background = GetBrush("SepCardBrush", Brushes.DimGray),
            BorderBrush = node.Tone is "Fail" or "Warn" ? accent : GetBrush("SepBorderBrush", Brushes.Gray),
            BorderThickness = new Thickness(node.Tone is "Fail" or "Warn" ? 1.5 : 1.0),
            Padding = padding,
            Cursor = Cursors.Hand,
            Tag = node,
            Effect = new DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 3,
                Opacity = 0.16,
                Color = Colors.Black,
            },
        };
    }

    private void AttachCardInteraction(Border card, LicenseTopologyNode node)
    {
        card.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _selectedNodeId = _selectedNodeId == node.Id ? null : node.Id;
            var sel = _selectedNodeId == null ? null : node;
            ApplyHighlight();
            UpdateInspector(sel);
            NodeSelected?.Invoke(sel);
        };
    }

    private void UpdateInspector(LicenseTopologyNode? node)
    {
        if (node == null)
        {
            _inspectorCard.Visibility = Visibility.Collapsed;
            return;
        }

        Brush accent = ResolveToneBrush(node.Tone, isEdge: false);
        _inspectorCard.Background = GetBrush("SepCardBrush", Brushes.DimGray);
        _inspectorCard.BorderBrush = accent;
        _inspectorCard.Effect = new DropShadowEffect { BlurRadius = 20, ShadowDepth = 4, Opacity = 0.28, Color = Colors.Black };

        var stack = new StackPanel();
        var hdr = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        hdr.Children.Add(new TextBlock
        {
            Text = $"{node.Title}  ({node.BadgeText})",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("SepTextBrush", Brushes.White),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var closeBtn = new Button
        {
            Content = "×",
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = GetBrush("SepText2Brush", Brushes.LightGray),
            Cursor = Cursors.Hand,
            Padding = new Thickness(6, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Top,
        };
        closeBtn.Click += (_, _) =>
        {
            _selectedNodeId = null;
            ApplyHighlight();
            UpdateInspector(null);
            NodeSelected?.Invoke(null);
        };
        Grid.SetColumn(closeBtn, 1);
        hdr.Children.Add(closeBtn);
        stack.Children.Add(hdr);

        var lines = node.DetailLines.Count > 0
            ? node.DetailLines
            : new List<string> { node.Subtitle, node.Meta };

        foreach (string line in lines.Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            stack.Children.Add(new TextBlock
            {
                Text = line,
                FontSize = 11.5,
                Foreground = GetBrush("SepText2Brush", Brushes.LightGray),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
            });
        }

        _inspectorCard.Child = stack;
        _inspectorCard.Visibility = Visibility.Visible;
    }

    private Ellipse CreatePortSocket(Point p, Brush fill)
    {
        var dot = new Ellipse
        {
            Width = 7.5,
            Height = 7.5,
            Fill = fill,
            Stroke = GetBrush("SepCardBrush", Brushes.Black),
            StrokeThickness = 1.5,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(dot, p.X - 3.75);
        Canvas.SetTop(dot, p.Y - 3.75);
        return dot;
    }

    private static Point EvalCubicBezier(Point p0, Point p1, Point p2, Point p3, double t)
    {
        double u = 1.0 - t;
        double tt = t * t;
        double uu = u * u;
        double uuu = uu * u;
        double ttt = tt * t;
        return new Point(
            uuu * p0.X + 3 * uu * t * p1.X + 3 * u * tt * p2.X + ttt * p3.X,
            uuu * p0.Y + 3 * uu * t * p1.Y + 3 * u * tt * p2.Y + ttt * p3.Y);
    }

    private static Color PickAvatarColor(string name)
    {
        int hash = 17;
        foreach (char c in name.ToUpperInvariant()) hash = hash * 31 + c;
        return AvatarPalette[Math.Abs(hash) % AvatarPalette.Length];
    }

    private static string GetInitials(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "?";
        string clean = name.Trim();
        return clean.Length <= 2 ? clean.ToUpperInvariant() : clean[..2].ToUpperInvariant();
    }

    private void ApplyHighlight()
    {
        var graph = Graph;
        if (graph == null) return;

        if (string.IsNullOrEmpty(_selectedNodeId))
        {
            foreach (var kv in _nodeVisuals)
            {
                kv.Value.Opacity = 1.0;
                if (kv.Value is Border b && b.Tag is LicenseTopologyNode n)
                {
                    b.BorderBrush = n.Tone is "Fail" or "Warn" ? ResolveToneBrush(n.Tone, false) : GetBrush("SepBorderBrush", Brushes.Gray);
                    b.BorderThickness = new Thickness(n.Tone is "Fail" or "Warn" ? 1.5 : 1.0);
                }
            }
            foreach (var (edge, path, label, sDot, eDot) in _edgeVisuals)
            {
                bool isVertical = edge.FromId == "pc" && edge.ToId == "server";
                path.Opacity = edge.Tone == "Idle" ? 0.25 : (isVertical ? 0.90 : 0.50);
                path.StrokeThickness = edge.SeatCount > 1 ? 2.6 : (edge.Tone is "Active" or "Ok" or "Warn" or "Fail" ? 1.85 : 1.15);
                if (label != null) label.Opacity = isVertical ? 1.0 : 0.88;
                if (sDot != null) sDot.Opacity = 1.0;
                if (eDot != null) eDot.Opacity = 1.0;
            }
            return;
        }

        var connected = new HashSet<string>(StringComparer.Ordinal) { _selectedNodeId };
        var queue = new Queue<string>();

        queue.Enqueue(_selectedNodeId);
        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            foreach (var e in graph.Edges)
                if (e.ToId == cur && connected.Add(e.FromId)) queue.Enqueue(e.FromId);
        }
        queue.Enqueue(_selectedNodeId);
        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            foreach (var e in graph.Edges)
                if (e.FromId == cur && connected.Add(e.ToId)) queue.Enqueue(e.ToId);
        }

        Brush accentBrush = GetBrush("SepAccentBrush", Brushes.DodgerBlue);
        foreach (var kv in _nodeVisuals)
        {
            bool hit = connected.Contains(kv.Key);
            kv.Value.Opacity = hit ? 1.0 : 0.30;
            if (kv.Value is Border b && b.Tag is LicenseTopologyNode n)
            {
                if (kv.Key == _selectedNodeId)
                {
                    b.BorderBrush = accentBrush;
                    b.BorderThickness = new Thickness(2.2);
                }
                else
                {
                    b.BorderBrush = n.Tone is "Fail" or "Warn" ? ResolveToneBrush(n.Tone, false) : GetBrush("SepBorderBrush", Brushes.Gray);
                    b.BorderThickness = new Thickness(n.Tone is "Fail" or "Warn" ? 1.5 : 1.0);
                }
            }
        }

        foreach (var (edge, path, label, sDot, eDot) in _edgeVisuals)
        {
            bool hit = connected.Contains(edge.FromId) && connected.Contains(edge.ToId);
            path.Opacity = hit ? 0.96 : 0.08;
            path.StrokeThickness = hit ? (edge.SeatCount > 1 ? 3.4 : 2.8) : 1.0;
            if (label != null) label.Opacity = hit ? 1.0 : 0.10;
            if (sDot != null) sDot.Opacity = hit ? 1.0 : 0.14;
            if (eDot != null) eDot.Opacity = hit ? 1.0 : 0.14;
        }
    }

    private Brush ResolveToneBrush(string tone, bool isEdge)
    {
        return tone switch
        {
            "Ok" or "Active" => GetBrush("SepSuccessBrush", Brushes.MediumSeaGreen),
            "Warn" => GetBrush("SepWarningBrush", Brushes.Orange),
            "Fail" => GetBrush("SepDangerBrush", Brushes.IndianRed),
            _ => isEdge ? GetBrush("SepBorderStrongBrush", Brushes.Gray) : GetBrush("SepText3Brush", Brushes.Gray),
        };
    }

    private Brush GetBrush(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;
}

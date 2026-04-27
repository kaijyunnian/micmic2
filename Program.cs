using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace micmic2;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
    }
}

// ---------------- Data model ----------------

internal sealed class Light
{
    public PointF Pos;        // world XY
    public float Height;      // world Z
    public float Intensity;
    public Color Color;
}

internal sealed class Scene
{
    public List<PointF> Vertices = new();
    public List<(int A, int B)> Edges = new();
    public List<int[]> Faces = new();          // CCW vertex indices
    public List<float> FaceHeights = new();    // extrusion per face
    public List<Color> FaceColors = new();
    public List<Light> Lights = new();

    public Scene Clone()
    {
        var s = new Scene
        {
            Vertices = new List<PointF>(Vertices),
            Edges = new List<(int, int)>(Edges),
            Faces = Faces.Select(f => (int[])f.Clone()).ToList(),
            FaceHeights = new List<float>(FaceHeights),
            FaceColors = new List<Color>(FaceColors),
            Lights = Lights.Select(l => new Light
            {
                Pos = l.Pos,
                Height = l.Height,
                Intensity = l.Intensity,
                Color = l.Color
            }).ToList()
        };
        return s;
    }

    public string ToThreeJsJson()
    {
        var sb = new StringBuilder();
        sb.Append("{\n  \"vertices\": [");
        for (int i = 0; i < Vertices.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append($"[{Vertices[i].X:0.###}, {Vertices[i].Y:0.###}, 0]");
        }
        sb.Append("],\n  \"faces\": [");
        for (int i = 0; i < Faces.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append("{ \"indices\": [").Append(string.Join(",", Faces[i]))
              .Append("], \"height\": ").Append(FaceHeights[i].ToString("0.###"))
              .Append(", \"color\": \"#").Append(FaceColors[i].R.ToString("X2"))
              .Append(FaceColors[i].G.ToString("X2"))
              .Append(FaceColors[i].B.ToString("X2")).Append("\" }");
        }
        sb.Append("],\n  \"lights\": [");
        for (int i = 0; i < Lights.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            var l = Lights[i];
            sb.Append($"{{ \"pos\": [{l.Pos.X:0.###}, {l.Pos.Y:0.###}, {l.Height:0.###}], ")
              .Append($"\"intensity\": {l.Intensity:0.###}, ")
              .Append($"\"color\": \"#{l.Color.R:X2}{l.Color.G:X2}{l.Color.B:X2}\" }}");
        }
        sb.Append("]\n}\n");
        return sb.ToString();
    }
}

// ---------------- Main form ----------------

internal sealed class MainForm : Form
{
    private enum Tool { DrawEdge, PlaceLight }

    private Scene _scene = new();
    private readonly Stack<Scene> _undo = new();
    private readonly Stack<Scene> _redo = new();

    private Tool _tool = Tool.DrawEdge;
    private bool _renderLit = true;

    // Active polyline being drawn (vertex indices in _scene.Vertices)
    private readonly List<int> _polyline = new();
    private PointF _hoverPoint;
    private bool _hoverValid;

    private DrawingPanel _drawPanel = null!;
    private RenderPanel _renderPanel = null!;
    private ToolStripStatusLabel _status = null!;
    private ToolStripButton _btnEdge = null!, _btnLight = null!, _btnLit = null!;

    private const float SnapRadius = 12f;

    public MainForm()
    {
        Text = "micmic2 — 2D Edges → 3D Lit Render";
        Width = 1400; Height = 850;
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;

        BuildUi();
        PushUndoSnapshot(); // baseline so first action can be undone back to empty
    }

    private void BuildUi()
    {
        var toolbar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden };
        _btnEdge = new ToolStripButton("✏ Draw Edges") { Checked = true, CheckOnClick = true };
        _btnLight = new ToolStripButton("💡 Place Light") { CheckOnClick = true };
        _btnEdge.Click += (_, _) => SetTool(Tool.DrawEdge);
        _btnLight.Click += (_, _) => SetTool(Tool.PlaceLight);

        var btnUndo = new ToolStripButton("↶ Undo");
        btnUndo.Click += (_, _) => Undo();
        var btnRedo = new ToolStripButton("↷ Redo");
        btnRedo.Click += (_, _) => Redo();

        _btnLit = new ToolStripButton("🔆 Lighting/Shadow ON")
        { Checked = true, CheckOnClick = true };
        _btnLit.Click += (_, _) =>
        {
            _renderLit = _btnLit.Checked;
            _btnLit.Text = _renderLit ? "🔆 Lighting/Shadow ON" : "⬛ Lighting/Shadow OFF";
            _renderPanel.Invalidate();
        };

        var btnSave = new ToolStripButton("📷 Save JPG");
        btnSave.Click += (_, _) => SaveJpg();

        var btnExport = new ToolStripButton("⇪ Export Three.js JSON");
        btnExport.Click += (_, _) => ExportThree();

        var btnClear = new ToolStripButton("🗑 Clear");
        btnClear.Click += (_, _) =>
        {
            PushUndoSnapshot();
            _scene = new Scene();
            _polyline.Clear();
            Refresh();
            _drawPanel.Invalidate();
            _renderPanel.Invalidate();
        };

        toolbar.Items.AddRange(new ToolStripItem[]
        {
            _btnEdge, _btnLight, new ToolStripSeparator(),
            btnUndo, btnRedo, new ToolStripSeparator(),
            _btnLit, btnSave, btnExport, new ToolStripSeparator(), btnClear
        });

        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            SplitterDistance = 700
        };

        _drawPanel = new DrawingPanel(this) { Dock = DockStyle.Fill, BackColor = Color.White };
        _renderPanel = new RenderPanel(this) { Dock = DockStyle.Fill, BackColor = Color.FromArgb(230, 240, 255) };

        split.Panel1.Controls.Add(_drawPanel);
        split.Panel2.Controls.Add(_renderPanel);

        var sb = new StatusStrip();
        _status = new ToolStripStatusLabel("Ready. Click in left panel to draw edges; close polygon by clicking the start point.");
        sb.Items.Add(_status);

        Controls.Add(split);
        Controls.Add(toolbar);
        Controls.Add(sb);

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) { _polyline.Clear(); _drawPanel.Invalidate(); }
            else if (e.Control && e.KeyCode == Keys.Z) Undo();
            else if (e.Control && e.KeyCode == Keys.Y) Redo();
        };
    }

    private void SetTool(Tool t)
    {
        _tool = t;
        _btnEdge.Checked = t == Tool.DrawEdge;
        _btnLight.Checked = t == Tool.PlaceLight;
        _polyline.Clear();
        _status.Text = t == Tool.DrawEdge
            ? "Edge mode: click points to draw; click start point to close into a face. ESC cancels."
            : "Light mode: click to place a light. Right-click a light to remove.";
        _drawPanel.Invalidate();
    }

    // ---------- Undo / redo ----------

    public void PushUndoSnapshot()
    {
        _undo.Push(_scene.Clone());
        _redo.Clear();
    }

    private void Undo()
    {
        if (_undo.Count == 0) return;
        _redo.Push(_scene.Clone());
        _scene = _undo.Pop();
        _polyline.Clear();
        _drawPanel.Invalidate();
        _renderPanel.Invalidate();
    }

    private void Redo()
    {
        if (_redo.Count == 0) return;
        _undo.Push(_scene.Clone());
        _scene = _redo.Pop();
        _polyline.Clear();
        _drawPanel.Invalidate();
        _renderPanel.Invalidate();
    }

    // ---------- Drawing-panel input handling ----------

    public Scene SceneRef => _scene;
    public IReadOnlyList<int> ActivePolyline => _polyline;
    public PointF HoverPoint => _hoverPoint;
    public bool HoverValid => _hoverValid;

    public void OnDrawPanelMouseMove(PointF p)
    {
        var snap = TrySnap(p, out _, out _);
        _hoverPoint = snap ?? p;
        _hoverValid = true;
        _drawPanel.Invalidate();
    }

    public void OnDrawPanelMouseLeave()
    {
        _hoverValid = false;
        _drawPanel.Invalidate();
    }

    public void OnDrawPanelClick(PointF p, MouseButtons btn)
    {
        if (_tool == Tool.PlaceLight)
        {
            if (btn == MouseButtons.Left)
            {
                PushUndoSnapshot();
                _scene.Lights.Add(new Light
                {
                    Pos = p,
                    Height = 120f,
                    Intensity = 1.0f,
                    Color = Color.White
                });
                _drawPanel.Invalidate();
                _renderPanel.Invalidate();
                _status.Text = $"Lights: {_scene.Lights.Count}";
            }
            else if (btn == MouseButtons.Right)
            {
                int idx = FindLightAt(p);
                if (idx >= 0)
                {
                    PushUndoSnapshot();
                    _scene.Lights.RemoveAt(idx);
                    _drawPanel.Invalidate();
                    _renderPanel.Invalidate();
                }
            }
            return;
        }

        // Edge draw mode
        if (btn != MouseButtons.Left) return;

        // Snap to existing vertex / edge
        var snap = TrySnap(p, out int snapVertex, out (int a, int b, float t)? edgeHit);

        // Determine vertex index for this click
        int vIndex;
        if (snapVertex >= 0)
        {
            vIndex = snapVertex;
        }
        else if (edgeHit is { } eh)
        {
            // Split the edge: insert new vertex on it
            PushUndoSnapshot();
            var pa = _scene.Vertices[eh.a];
            var pb = _scene.Vertices[eh.b];
            var np = new PointF(
                pa.X + (pb.X - pa.X) * eh.t,
                pa.Y + (pb.Y - pa.Y) * eh.t);
            _scene.Vertices.Add(np);
            vIndex = _scene.Vertices.Count - 1;

            // Remove old edge, add two halves
            _scene.Edges.RemoveAll(e =>
                (e.A == eh.a && e.B == eh.b) || (e.A == eh.b && e.B == eh.a));
            _scene.Edges.Add((eh.a, vIndex));
            _scene.Edges.Add((vIndex, eh.b));
        }
        else
        {
            PushUndoSnapshot();
            _scene.Vertices.Add(p);
            vIndex = _scene.Vertices.Count - 1;
        }

        // If clicking the polyline's start point → close face
        if (_polyline.Count >= 2 && vIndex == _polyline[0])
        {
            // Add closing edge
            AddEdgeUnique(_polyline[^1], vIndex);
            // Build face
            var faceIndices = _polyline.ToArray();
            EnsureCcw(faceIndices);
            _scene.Faces.Add(faceIndices);
            _scene.FaceHeights.Add(60f);
            _scene.FaceColors.Add(RandomFaceColor());
            _polyline.Clear();
            _status.Text = $"Face added. Total faces: {_scene.Faces.Count}";
        }
        else
        {
            if (_polyline.Count > 0 && _polyline[^1] != vIndex)
                AddEdgeUnique(_polyline[^1], vIndex);
            if (_polyline.Count == 0 || _polyline[^1] != vIndex)
                _polyline.Add(vIndex);
        }

        _drawPanel.Invalidate();
        _renderPanel.Invalidate();
    }

    private void AddEdgeUnique(int a, int b)
    {
        if (a == b) return;
        if (_scene.Edges.Any(e => (e.A == a && e.B == b) || (e.A == b && e.B == a))) return;
        _scene.Edges.Add((a, b));
    }

    private int FindLightAt(PointF p)
    {
        for (int i = 0; i < _scene.Lights.Count; i++)
        {
            var l = _scene.Lights[i];
            if (Dist(l.Pos, p) <= 14f) return i;
        }
        return -1;
    }

    // Snap p to nearest vertex (priority) or edge within SnapRadius
    private PointF? TrySnap(PointF p, out int vertexIndex,
        out (int a, int b, float t)? edgeHit)
    {
        vertexIndex = -1;
        edgeHit = null;

        // Vertex first
        float best = SnapRadius;
        for (int i = 0; i < _scene.Vertices.Count; i++)
        {
            float d = Dist(_scene.Vertices[i], p);
            if (d < best) { best = d; vertexIndex = i; }
        }
        if (vertexIndex >= 0) return _scene.Vertices[vertexIndex];

        // Edge
        float bestE = SnapRadius;
        foreach (var e in _scene.Edges)
        {
            var pa = _scene.Vertices[e.A];
            var pb = _scene.Vertices[e.B];
            float t = ProjectParam(pa, pb, p);
            if (t < 0 || t > 1) continue;
            var proj = new PointF(pa.X + (pb.X - pa.X) * t, pa.Y + (pb.Y - pa.Y) * t);
            float d = Dist(proj, p);
            if (d < bestE) { bestE = d; edgeHit = (e.A, e.B, t); }
        }
        if (edgeHit is { } eh)
        {
            var pa = _scene.Vertices[eh.a];
            var pb = _scene.Vertices[eh.b];
            return new PointF(pa.X + (pb.X - pa.X) * eh.t, pa.Y + (pb.Y - pa.Y) * eh.t);
        }
        return null;
    }

    private static float Dist(PointF a, PointF b)
        => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static float ProjectParam(PointF a, PointF b, PointF p)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        float len2 = dx * dx + dy * dy;
        if (len2 < 1e-6f) return -1;
        return ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2;
    }

    private void EnsureCcw(int[] face)
    {
        // Signed area (note screen Y is down — we treat polygon in math sense; flip).
        double area = 0;
        for (int i = 0; i < face.Length; i++)
        {
            var p = _scene.Vertices[face[i]];
            var q = _scene.Vertices[face[(i + 1) % face.Length]];
            area += (q.X - p.X) * (q.Y + p.Y);
        }
        if (area < 0) Array.Reverse(face); // ensure consistent winding
    }

    private static readonly Random _rng = new();
    private static Color RandomFaceColor()
    {
        // Pleasant pastel
        return Color.FromArgb(
            180 + _rng.Next(60),
            180 + _rng.Next(60),
            180 + _rng.Next(60));
    }

    // ---------- File output ----------

    private void SaveJpg()
    {
        using var sfd = new SaveFileDialog { Filter = "JPEG|*.jpg", FileName = "render.jpg" };
        if (sfd.ShowDialog(this) != DialogResult.OK) return;

        using var bmp = new Bitmap(_renderPanel.Width, _renderPanel.Height);
        _renderPanel.DrawTo(bmp);
        bmp.Save(sfd.FileName, ImageFormat.Jpeg);
        _status.Text = "Saved " + sfd.FileName;
    }

    private void ExportThree()
    {
        using var sfd = new SaveFileDialog { Filter = "Three.js JSON|*.json", FileName = "scene.json" };
        if (sfd.ShowDialog(this) != DialogResult.OK) return;
        File.WriteAllText(sfd.FileName, _scene.ToThreeJsJson());
        _status.Text = "Exported " + sfd.FileName;
    }

    public bool LightingEnabled => _renderLit;
}

// ---------------- 2D drawing panel ----------------

internal sealed class DrawingPanel : Panel
{
    private readonly MainForm _owner;

    public DrawingPanel(MainForm owner)
    {
        _owner = owner;
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);

        MouseClick += (_, e) => _owner.OnDrawPanelClick(e.Location, e.Button);
        MouseMove += (_, e) => _owner.OnDrawPanelMouseMove(e.Location);
        MouseLeave += (_, _) => _owner.OnDrawPanelMouseLeave();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        DrawGrid(g);
        var s = _owner.SceneRef;

        // Faces (filled lightly)
        using (var fillBrush = new SolidBrush(Color.FromArgb(60, 100, 150, 220)))
        {
            foreach (var f in s.Faces)
            {
                var pts = f.Select(i => s.Vertices[i]).ToArray();
                g.FillPolygon(fillBrush, pts);
            }
        }

        // Edges
        using (var pen = new Pen(Color.FromArgb(40, 40, 40), 1.6f))
        {
            foreach (var ed in s.Edges)
                g.DrawLine(pen, s.Vertices[ed.A], s.Vertices[ed.B]);
        }

        // Polyline preview
        var poly = _owner.ActivePolyline;
        if (poly.Count > 0)
        {
            using var prevPen = new Pen(Color.OrangeRed, 2f) { DashStyle = DashStyle.Dash };
            for (int i = 0; i < poly.Count - 1; i++)
                g.DrawLine(prevPen, s.Vertices[poly[i]], s.Vertices[poly[i + 1]]);
            if (_owner.HoverValid)
                g.DrawLine(prevPen, s.Vertices[poly[^1]], _owner.HoverPoint);
        }

        // Vertices
        foreach (var v in s.Vertices)
            g.FillEllipse(Brushes.Black, v.X - 2.5f, v.Y - 2.5f, 5, 5);

        // Hover snap marker
        if (_owner.HoverValid)
        {
            using var p = new Pen(Color.DodgerBlue, 1.5f);
            g.DrawEllipse(p, _owner.HoverPoint.X - 7, _owner.HoverPoint.Y - 7, 14, 14);
        }

        // Lights
        foreach (var l in s.Lights)
            DrawLightIcon(g, l.Pos, l.Color);

        // Hint
        using var f0 = new Font("Segoe UI", 9f);
        g.DrawString("2D edges panel — left: draw / place light, right: remove light, ESC: cancel polyline",
            f0, Brushes.DimGray, 6, Height - 22);
    }

    private static void DrawLightIcon(Graphics g, PointF p, Color c)
    {
        // Lighter / bulb glyph
        using var glow = new SolidBrush(Color.FromArgb(80, c));
        g.FillEllipse(glow, p.X - 14, p.Y - 14, 28, 28);
        using var body = new SolidBrush(c);
        g.FillEllipse(body, p.X - 6, p.Y - 6, 12, 12);
        using var pen = new Pen(Color.DarkGoldenrod, 1.4f);
        g.DrawEllipse(pen, p.X - 6, p.Y - 6, 12, 12);
        g.DrawLine(pen, p.X, p.Y + 6, p.X, p.Y + 11);
    }

    private void DrawGrid(Graphics g)
    {
        using var pen = new Pen(Color.FromArgb(235, 235, 235));
        const int step = 25;
        for (int x = 0; x < Width; x += step) g.DrawLine(pen, x, 0, x, Height);
        for (int y = 0; y < Height; y += step) g.DrawLine(pen, 0, y, Width, y);
    }
}

// ---------------- 3D render panel ----------------

internal sealed class RenderPanel : Panel
{
    private readonly MainForm _owner;

    // Camera: tilt around X axis, then orthographic.
    private const float TiltDeg = 55f;

    public RenderPanel(MainForm owner)
    {
        _owner = owner;
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        DrawTo(e.Graphics, Width, Height);
    }

    public void DrawTo(Bitmap bmp)
    {
        using var g = Graphics.FromImage(bmp);
        g.Clear(BackColor);
        DrawTo(g, bmp.Width, bmp.Height);
    }

    private void DrawTo(Graphics g, int w, int h)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var s = _owner.SceneRef;
        bool lit = _owner.LightingEnabled;

        // Sky gradient
        using (var sky = new LinearGradientBrush(
                   new Rectangle(0, 0, w, h / 2 + 1),
                   Color.FromArgb(180, 210, 250),
                   Color.FromArgb(235, 245, 255), 90f))
            g.FillRectangle(sky, 0, 0, w, h / 2);
        using (var ground = new LinearGradientBrush(
                   new Rectangle(0, h / 2, w, h - h / 2),
                   Color.FromArgb(220, 220, 220),
                   Color.FromArgb(170, 170, 175), 90f))
            g.FillRectangle(ground, 0, h / 2, w, h - h / 2);

        if (s.Faces.Count == 0 && s.Vertices.Count == 0)
        {
            using var f = new Font("Segoe UI", 10f);
            g.DrawString("Draw closed polygons in the left panel to render here.",
                f, Brushes.DimGray, 12, 12);
            return;
        }

        // World → camera setup: center model around screen center, scale to fit
        var (cx, cy, scale) = ComputeFit(s, w, h);

        float tilt = TiltDeg * MathF.PI / 180f;
        float cosT = MathF.Cos(tilt), sinT = MathF.Sin(tilt);

        PointF Project(float x, float y, float z)
        {
            // center first
            float wx = (x - cx) * scale;
            float wy = (y - cy) * scale;
            float wz = z * scale;
            // tilt around X axis: y' = y*cos - z*sin, z' = y*sin + z*cos
            float py = wy * cosT - wz * sinT;
            return new PointF(w / 2f + wx, h * 0.55f + py);
        }

        // Build all renderable polygons (top + sides), with depth + 3D normal
        var polys = new List<RenderPoly>();
        for (int fi = 0; fi < s.Faces.Count; fi++)
        {
            var face = s.Faces[fi];
            float fh = s.FaceHeights[fi];
            var col = s.FaceColors[fi];

            // Top polygon
            var topPts3 = face.Select(i => new Vec3(s.Vertices[i].X, s.Vertices[i].Y, fh)).ToArray();
            polys.Add(new RenderPoly
            {
                World = topPts3,
                Screen = topPts3.Select(v => Project(v.X, v.Y, v.Z)).ToArray(),
                Normal = new Vec3(0, 0, 1),
                BaseColor = col
            });

            // Side polygons
            for (int i = 0; i < face.Length; i++)
            {
                var a = s.Vertices[face[i]];
                var b = s.Vertices[face[(i + 1) % face.Length]];
                float dx = b.X - a.X, dy = b.Y - a.Y;
                // Outward normal (CCW polygon, screen-y-down): for our EnsureCcw using
                // (q.X-p.X)*(q.Y+p.Y) the "positive" winding here gives outward as (dy, -dx).
                var n = new Vec3(dy, -dx, 0).Normalized();
                var quad = new[]
                {
                    new Vec3(a.X, a.Y, 0),
                    new Vec3(b.X, b.Y, 0),
                    new Vec3(b.X, b.Y, fh),
                    new Vec3(a.X, a.Y, fh),
                };
                polys.Add(new RenderPoly
                {
                    World = quad,
                    Screen = quad.Select(v => Project(v.X, v.Y, v.Z)).ToArray(),
                    Normal = n,
                    BaseColor = ShiftColor(col, -20)
                });
            }
        }

        // Shadows: project each top polygon onto z=0 from each light, then onto screen
        if (lit)
        {
            foreach (var l in s.Lights)
            {
                foreach (var poly in polys.Where(p => p.Normal.Z > 0.5f))
                {
                    var projected = new PointF[poly.World.Length];
                    bool ok = true;
                    for (int i = 0; i < poly.World.Length; i++)
                    {
                        var P = poly.World[i];
                        // light at (lx, ly, lz). Project P along ray from light to ground z=0
                        float lz = l.Height;
                        if (lz - P.Z <= 0.001f) { ok = false; break; }
                        float t = lz / (lz - P.Z);
                        float gx = l.Pos.X + (P.X - l.Pos.X) * t;
                        float gy = l.Pos.Y + (P.Y - l.Pos.Y) * t;
                        projected[i] = Project(gx, gy, 0);
                    }
                    if (!ok) continue;
                    using var sh = new SolidBrush(Color.FromArgb(55, 0, 0, 0));
                    g.FillPolygon(sh, projected);
                }
            }
        }

        // Painter's sort by max screen Y of polygon (further = drawn first)
        // Use centroid in tilted-camera space (== average screen Y)
        polys.Sort((p1, p2) =>
            p1.Screen.Average(s2 => s2.Y).CompareTo(p2.Screen.Average(s2 => s2.Y)));

        // Draw polygons
        foreach (var poly in polys)
        {
            Color shaded;
            if (lit)
            {
                shaded = Shade(poly, s.Lights);
            }
            else
            {
                shaded = poly.BaseColor;
            }

            using var br = new SolidBrush(shaded);
            using var pen = new Pen(Color.FromArgb(160, 30, 30, 30), 1.0f);
            g.FillPolygon(br, poly.Screen);
            g.DrawPolygon(pen, poly.Screen);
        }

        // Draw lights as little glyphs in 3D
        foreach (var l in s.Lights)
        {
            var p = Project(l.Pos.X, l.Pos.Y, l.Height);
            using var glow = new SolidBrush(Color.FromArgb(120, l.Color));
            g.FillEllipse(glow, p.X - 10, p.Y - 10, 20, 20);
            using var body = new SolidBrush(l.Color);
            g.FillEllipse(body, p.X - 4, p.Y - 4, 8, 8);
            // Stem to ground
            var ground = Project(l.Pos.X, l.Pos.Y, 0);
            using var stem = new Pen(Color.FromArgb(120, 60, 60, 60), 1f) { DashStyle = DashStyle.Dot };
            g.DrawLine(stem, p, ground);
        }

        using var hint = new Font("Segoe UI", 9f);
        g.DrawString($"3D render — lighting: {(lit ? "ON" : "OFF")}, lights: {s.Lights.Count}, faces: {s.Faces.Count}",
            hint, Brushes.DimGray, 8, h - 22);
    }

    private static (float cx, float cy, float scale) ComputeFit(Scene s, int w, int h)
    {
        if (s.Vertices.Count == 0) return (0, 0, 1);
        float minX = s.Vertices.Min(v => v.X), maxX = s.Vertices.Max(v => v.X);
        float minY = s.Vertices.Min(v => v.Y), maxY = s.Vertices.Max(v => v.Y);
        float maxH = s.FaceHeights.DefaultIfEmpty(0f).Max();
        maxY += maxH; // include vertical extrusion in fit
        float spanX = MathF.Max(1, maxX - minX);
        float spanY = MathF.Max(1, maxY - minY);
        float sx = (w * 0.7f) / spanX;
        float sy = (h * 0.65f) / spanY;
        float scale = MathF.Min(sx, sy);
        return ((minX + maxX) * 0.5f, (minY + maxY) * 0.5f, scale);
    }

    private static Color Shade(RenderPoly poly, List<Light> lights)
    {
        // Ambient
        float r = 0.25f, gC = 0.25f, b = 0.25f;
        var n = poly.Normal;

        // centroid of world poly
        var cx = poly.World.Average(v => v.X);
        var cy = poly.World.Average(v => v.Y);
        var cz = poly.World.Average(v => v.Z);

        foreach (var L in lights)
        {
            var ld = new Vec3(L.Pos.X - cx, L.Pos.Y - cy, L.Height - cz);
            float dist = ld.Length();
            if (dist < 0.001f) continue;
            var ldn = ld.Scaled(1f / dist);
            float diff = MathF.Max(0, n.Dot(ldn));
            float atten = 1f / (1f + dist * 0.0015f + dist * dist * 0.0000015f);
            float strength = diff * atten * L.Intensity;
            r += strength * (L.Color.R / 255f);
            gC += strength * (L.Color.G / 255f);
            b += strength * (L.Color.B / 255f);
        }

        byte br = (byte)Math.Clamp(poly.BaseColor.R * r, 0, 255);
        byte bg = (byte)Math.Clamp(poly.BaseColor.G * gC, 0, 255);
        byte bb = (byte)Math.Clamp(poly.BaseColor.B * b, 0, 255);
        return Color.FromArgb(br, bg, bb);
    }

    private static Color ShiftColor(Color c, int delta)
        => Color.FromArgb(
            Math.Clamp(c.R + delta, 0, 255),
            Math.Clamp(c.G + delta, 0, 255),
            Math.Clamp(c.B + delta, 0, 255));

    private sealed class RenderPoly
    {
        public Vec3[] World = Array.Empty<Vec3>();
        public PointF[] Screen = Array.Empty<PointF>();
        public Vec3 Normal;
        public Color BaseColor;
    }

    private readonly struct Vec3
    {
        public readonly float X, Y, Z;
        public Vec3(float x, float y, float z) { X = x; Y = y; Z = z; }
        public float Length() => MathF.Sqrt(X * X + Y * Y + Z * Z);
        public Vec3 Normalized()
        {
            float l = Length();
            return l < 1e-6f ? new Vec3(0, 0, 1) : new Vec3(X / l, Y / l, Z / l);
        }
        public Vec3 Scaled(float s) => new(X * s, Y * s, Z * s);
        public float Dot(Vec3 o) => X * o.X + Y * o.Y + Z * o.Z;
    }
}

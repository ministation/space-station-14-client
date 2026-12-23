using System;
using System.Collections.Generic;
using System.Numerics;

namespace LightmapBench;

// Behaviour checks for the CPU lightmap: cell rasterizer, wall bleed, wall-cell mask,
// bilinear sampling and light colour space. The rasterizer checks work on the float
// accumulation buffer; SampleRendered mirrors mobile-lightmap.swsl on the 8-bit RGBA
// pixels so light leaking across a wall through filtering is caught too.
public static class Checks
{
    // Every station map in the content repo sits at a fractional world offset, see
    // Resources/Maps/_Mini/amber.yml. That offset used to cut each wall tile into two
    // cells and mark the floor around it solid.
    private static readonly Vector2 GridOrigin = new(0.53697205f, 0.547603f);

    private static readonly Vector2[] Box =
    {
        new(-0.5f, -0.5f), new(0.5f, -0.5f), new(0.5f, 0.5f), new(-0.5f, 0.5f),
    };

    private sealed record LightSpec(
        Vector2 Position,
        float Radius,
        float Energy = 1f,
        bool CastShadows = true,
        Color? LightColor = null);

    public static bool Run()
    {
        var ok = true;
        ok &= Room();
        ok &= Corridor();
        ok &= ThickWallBleed();
        ok &= WallBrightness();
        ok &= WallLeakBilinear();
        ok &= WallLampOneSide();
        ok &= CornerAndPillar();
        ok &= LinearLightColor();
        Console.WriteLine(ok ? "  all behaviour checks pass" : "  BEHAVIOUR CHECKS FAILED");
        Console.WriteLine();
        return ok;
    }

    // A closed room: walls must be exactly one cell each, the floor around them must
    // stay open and lit, every wall tile must be lit (bleed), and no light may escape
    // through the walls.
    private static bool Room()
    {
        const int w = 15;
        const int h = 11;
        var wall = Border(w, h);
        var frame = BuildFrame(wall, w, h, new LightSpec(new Vector2(w / 2f, h / 2f), 9f));
        var map = new OptimizedLightmap();
        var cells = Run(map, frame);

        var errors = 0;
        var solid = 0;
        var solidTotal = 0;
        var litWalls = 0;
        var wallTotal = 0;
        var litFloorRing = 0;
        var floorRing = 0;
        var lightOutside = 0;
        for (var i = 0; i < cells; i++)
        {
            if (map.Solid[i])
                solid++;

            var (tx, ty) = Tile(CellCenter(map, i));
            var inside = tx >= 0 && ty >= 0 && tx < w && ty < h;
            var lum = Lum(map, i);
            if (!inside)
            {
                if (lum > 0f)
                    lightOutside++;
                continue;
            }

            if (wall[tx, ty])
            {
                wallTotal++;
                if (!map.Solid[i])
                    errors++;
                if (lum > 0f)
                    litWalls++;
            }
            else
            {
                solidTotal++;
                if (map.Solid[i])
                    errors++;

                if (!TouchesWall(wall, w, h, tx, ty))
                    continue;

                floorRing++;
                if (lum > 0f)
                    litFloorRing++;
            }
        }

        var pass = errors == 0 && solid == wallTotal && lightOutside == 0 &&
                   litFloorRing == floorRing && litWalls == wallTotal;
        Report("room", pass,
            $"solid={solid}/{wallTotal} floors={solidTotal} errors={errors} litWall={litWalls}/{wallTotal} " +
            $"litFloorRing={litFloorRing}/{floorRing} lightOutside={lightOutside}");
        return pass;
    }

    // A one tile wide corridor used to be solid end to end: every floor cell touches
    // two walls, so nothing inside it was lit except the light itself.
    private static bool Corridor()
    {
        const int w = 13;
        const int h = 3;
        var wall = new bool[w, h];
        var walls = 0;
        var floors = 0;
        for (var x = 0; x < w; x++)
        {
            for (var y = 0; y < h; y++)
            {
                wall[x, y] = y != 1 || x == 0 || x == w - 1;
                if (wall[x, y])
                    walls++;
                else
                    floors++;
            }
        }

        var frame = BuildFrame(wall, w, h, new LightSpec(new Vector2(w / 2f, h / 2f), 8f));
        var map = new OptimizedLightmap();
        var cells = Run(map, frame);

        var solidFloor = 0;
        var litFloor = 0;
        var solidWalls = 0;
        var litWalls = 0;
        for (var i = 0; i < cells; i++)
        {
            var (tx, ty) = Tile(CellCenter(map, i));
            if (tx < 0 || ty < 0 || tx >= w || ty >= h)
                continue;

            if (wall[tx, ty])
            {
                if (map.Solid[i])
                    solidWalls++;
                if (Lum(map, i) > 0f)
                    litWalls++;
                continue;
            }

            if (map.Solid[i])
                solidFloor++;
            else if (Lum(map, i) > 0f)
                litFloor++;
        }

        var pass = solidFloor == 0 && litFloor == floors && solidWalls == walls && litWalls == walls;
        Report("corridor", pass,
            $"solidFloor={solidFloor} litFloor={litFloor}/{floors} wall={litWalls}/{walls}");
        return pass;
    }

    // A three tile thick wall: the first row takes 55% of the floor, the second and third
    // rows take 55% of the row before them and must not be black. BFS must not light any
    // wall cell itself and must not change the floor.
    private static bool ThickWallBleed()
    {
        const int w = 13;
        const int h = 10;
        // Border walls seal the map so light cannot wrap around the ends of the thick wall.
        var wall = Border(w, h);
        for (var x = 0; x < w; x++)
        {
            wall[x, 1] = true;
            wall[x, 2] = true;
        }

        var frame = BuildFrame(wall, w, h, new LightSpec(new Vector2(w / 2f, 4.5f), 10f));
        var plain = new OptimizedLightmap { Bleed = false };
        var bled = new OptimizedLightmap();
        var cells = Run(plain, frame);
        if (cells != Run(bled, frame))
            throw new InvalidOperationException("grid size differs");

        var floorDiff = 0;
        var plainLitWalls = 0;
        for (var i = 0; i < cells; i++)
        {
            if (!plain.Solid[i])
            {
                if (plain.Accum[i * 3] != bled.Accum[i * 3] ||
                    plain.Accum[i * 3 + 1] != bled.Accum[i * 3 + 1] ||
                    plain.Accum[i * 3 + 2] != bled.Accum[i * 3 + 2])
                    floorDiff++;
            }
            else if (Lum(plain, i) > 0f)
            {
                plainLitWalls++;
            }
        }

        var centerX = w / 2;
        var first = CellOf(bled, GridOrigin + new Vector2(centerX + 0.5f, 2.5f));
        var second = CellOf(bled, GridOrigin + new Vector2(centerX + 0.5f, 1.5f));
        var third = CellOf(bled, GridOrigin + new Vector2(centerX + 0.5f, 0.5f));
        var openMax = 0f;
        for (var dx = -1; dx <= 1; dx++)
        {
            var neighbour = CellOf(bled, GridOrigin + new Vector2(centerX + dx + 0.5f, 3.5f));
            openMax = MathF.Max(openMax, Lum(bled, neighbour));
        }

        var firstOk = MathF.Abs(Lum(bled, first) - 0.55f * openMax) <= 1e-3f;
        var secondOk = Lum(bled, second) > 0f && Lum(bled, second) <= 0.55f * Lum(bled, first) + 1e-3f;
        var thirdOk = Lum(bled, third) > 0f && Lum(bled, third) <= 0.55f * Lum(bled, second) + 1e-3f;
        var allRowsLit = true;
        for (var cx = 1; cx < w - 1; cx++)
        {
            allRowsLit &= Lum(bled, CellOf(bled, GridOrigin + new Vector2(cx + 0.5f, 2.5f))) > 0f;
            allRowsLit &= Lum(bled, CellOf(bled, GridOrigin + new Vector2(cx + 0.5f, 1.5f))) > 0f;
            allRowsLit &= Lum(bled, CellOf(bled, GridOrigin + new Vector2(cx + 0.5f, 0.5f))) > 0f;
        }

        var pass = floorDiff == 0 && plainLitWalls == 0 && firstOk && secondOk && thirdOk && allRowsLit;
        Report("thick wall bleed", pass,
            $"floorDiff={floorDiff} plainLitWalls={plainLitWalls} rows={Lum(bled, first):F3}/{Lum(bled, second):F3}/{Lum(bled, third):F3} " +
            $"openMax={openMax:F3} allRowsLit={allRowsLit}");
        return pass;
    }

    // Every wall tile with an open neighbour must be exactly 55% of the brightest open
    // neighbour, not full BFS brightness, and the rendered wall tile must be flat at
    // that value (so its edge does not interpolate into the floor).
    private static bool WallBrightness()
    {
        const int w = 11;
        const int h = 11;
        var wall = Border(w, h);
        var frame = BuildFrame(wall, w, h, new LightSpec(new Vector2(w / 2f, h / 2f), 8f));
        var map = new OptimizedLightmap();
        var cells = Run(map, frame);

        var maxError = 0f;
        var tooBright = 0;
        var flatErrors = 0;
        var checkedWalls = 0;
        var maxOpen = 0f;
        var maxWall = 0f;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                if (!wall[x, y])
                    continue;

                var index = CellOf(map, GridOrigin + new Vector2(x + 0.5f, y + 0.5f));
                var wallLum = Lum(map, index);
                var openMax = 0f;
                var neighbourMax = 0f;
                for (var dy = -1; dy <= 1; dy++)
                {
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0)
                            continue;

                        var nx = x + dx;
                        var ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h)
                            continue;

                        var neighbourLum = Lum(map, CellOf(map, GridOrigin + new Vector2(nx + 0.5f, ny + 0.5f)));
                        neighbourMax = MathF.Max(neighbourMax, neighbourLum);
                        if (!wall[nx, ny])
                            openMax = MathF.Max(openMax, neighbourLum);
                    }
                }

                // Walls are bleed-only: a cell with a lit open neighbour takes 55% of it, and
                // any extra comes from a wall neighbour at 55% too. Never full BFS brightness.
                var expected = 0.55f * openMax;
                maxError = MathF.Max(maxError, MathF.Abs(wallLum - expected));
                if (wallLum > 0.55f * neighbourMax + 1e-3f)
                    tooBright++;
                if (openMax > 0.05f && wallLum >= 0.8f * openMax)
                    tooBright++;
                maxOpen = MathF.Max(maxOpen, openMax);
                maxWall = MathF.Max(maxWall, wallLum);

                // Point inside the wall cell near its edge, still on the wall tile.
                var rendered = SampleRendered(map, GridOrigin + new Vector2(x + 0.95f, y + 0.5f));
                if (MathF.Abs(rendered - wallLum) > 0.01f)
                    flatErrors++;
                checkedWalls++;
            }
        }

        // Open floor must still interpolate: at the edge between the centre cell and the
        // next cell the rendered value is their average, not a flat nearest sample.
        var centre = Lum(map, CellOf(map, GridOrigin + new Vector2(5.5f, 5.5f)));
        var next = Lum(map, CellOf(map, GridOrigin + new Vector2(6.5f, 5.5f)));
        var edgeRendered = SampleRendered(map, GridOrigin + new Vector2(6.0f, 5.5f));
        var smoothOk = MathF.Abs(centre - next) > 0.02f &&
                       MathF.Abs(edgeRendered - (centre + next) * 0.5f) <= 0.02f;

        var pass = checkedWalls == 40 && tooBright == 0 && maxError <= 1e-3f && flatErrors == 0 &&
                   maxWall <= 0.55f * maxOpen + 1e-3f && smoothOk;
        Report("wall brightness", pass,
            $"walls={checkedWalls} maxError={maxError:F4} maxWall={maxWall:F3} (floor {maxOpen:F3}) " +
            $"tooBright={tooBright} flatErrors={flatErrors} smooth={smoothOk}");
        return pass;
    }

    // A lit room next to a dark one, separated by a one and by a two tile thick wall.
    // No grid cell and no bilinearly filtered point behind the wall may receive light,
    // while the wall tile itself and the floor in the lit room stay lit.
    private static bool WallLeakBilinear()
    {
        var pass = true;
        foreach (var thickness in new[] { 1, 2 })
        {
            var w = 8 + thickness + 3;
            const int h = 9;
            var wall = Border(w, h);
            for (var y = 0; y < h; y++)
            {
                for (var x = 6; x < 6 + thickness; x++)
                    wall[x, y] = true;
            }

            var frame = BuildFrame(wall, w, h, new LightSpec(new Vector2(4.5f, 4.5f), 8f, 1.5f));
            var map = new OptimizedLightmap();
            var cells = Run(map, frame);

            var darkGrid = 0;
            var darkRendered = 0;
            var naiveLeak = 0;
            var maskErrors = 0;
            var darkX = 6 + thickness;
            for (var i = 0; i < cells; i++)
            {
                var alpha = Pixel(map, i % map.Width, i / map.Width).W;
                if (alpha != (map.Solid[i] ? 1f : 0f))
                    maskErrors++;
            }

            for (var y = 1; y < h - 1; y++)
            {
                for (var x = darkX + 1; x < w - 1; x++)
                {
                    if (Lum(map, CellOf(map, GridOrigin + new Vector2(x + 0.5f, y + 0.5f))) > 0f)
                        darkGrid++;
                }

                for (var step = 0; step <= 8; step++)
                {
                    var wx = GridOrigin.X + darkX + 0.01f + step * 0.125f;
                    var wy = GridOrigin.Y + y + 0.5f;
                    if (SampleRendered(map, new Vector2(wx, wy)) > 0.002f)
                        darkRendered++;
                    // Unmasked bilinear would interpolate the bright wall cell into the dark
                    // room; the alpha mask in the shader is what prevents it.
                    if (SampleBilinear(map, new Vector2(wx, wy)) > 0.002f)
                        naiveLeak++;
                }
            }

            var wallCell = CellOf(map, GridOrigin + new Vector2(6.5f, 4.5f));
            var litFloorCell = CellOf(map, GridOrigin + new Vector2(5.5f, 4.5f));
            var wallLum = Lum(map, wallCell);
            var floorLum = Lum(map, litFloorCell);
            var wallRendered = SampleRendered(map, GridOrigin + new Vector2(6.98f, 4.5f));
            var floorBeforeWall = SampleRendered(map, GridOrigin + new Vector2(5.5f, 4.5f));
            var darkEdge = SampleRendered(map, GridOrigin + new Vector2(darkX + 0.01f, 4.5f));

            var ok = darkGrid == 0 && darkRendered == 0 && maskErrors == 0 && naiveLeak > 0 &&
                     wallLum > 0.05f && floorLum > 0.1f &&
                     wallRendered > 0.05f && MathF.Abs(wallRendered - wallLum) <= 0.01f &&
                     floorBeforeWall > 0.1f && darkEdge <= 0.002f;
            Report($"wall leak {thickness}t", ok,
                $"darkGrid={darkGrid} darkRendered={darkRendered} naiveLeak={naiveLeak} maskErrors={maskErrors} " +
                $"wall={wallLum:F3} renderedWall={wallRendered:F3} floor={floorLum:F3} darkEdge={darkEdge:F4}");
            pass &= ok;
        }

        return pass;
    }

    // A wall lamp sits on the boundary between its wall tile and the room it faces:
    // half of the offsets land in the wall cell. It must light only the facing room and
    // the wall, never the room on the other side of the wall.
    private static bool WallLampOneSide()
    {
        const int w = 13;
        const int h = 13;
        var wall = Border(w, h);
        for (var x = 0; x < w; x++)
            wall[x, 6] = true;

        var pass = true;
        var cases = new (string Name, Vector2 Pos, int LitSide)[]
        {
            ("lamp south face", new Vector2(6.5f, 6.0f), 0),
            ("lamp north face", new Vector2(6.5f, 7.0f), 1),
            ("lamp in wall centre", new Vector2(6.5f, 6.5f), -1),
        };

        foreach (var (name, pos, litSide) in cases)
        {
            var frame = BuildFrame(wall, w, h, new LightSpec(pos, 8f, 1.5f));
            var map = new OptimizedLightmap();
            Run(map, frame);

            var maxSouth = 0f;
            var maxNorth = 0f;
            for (var x = 1; x < w - 1; x++)
            {
                for (var y = 1; y < 6; y++)
                    maxSouth = MathF.Max(maxSouth, Lum(map, CellOf(map, GridOrigin + new Vector2(x + 0.5f, y + 0.5f))));
                for (var y = 7; y < h - 1; y++)
                    maxNorth = MathF.Max(maxNorth, Lum(map, CellOf(map, GridOrigin + new Vector2(x + 0.5f, y + 0.5f))));
            }

            var wallLum = Lum(map, CellOf(map, GridOrigin + new Vector2(6.5f, 6.5f)));
            var southRendered = SampleRendered(map, GridOrigin + new Vector2(6.5f, 3.5f));
            var northRendered = SampleRendered(map, GridOrigin + new Vector2(6.5f, 9.5f));
            // Point just behind the wall on either side: the dark room must stay at zero.
            var southBehind = SampleRendered(map, GridOrigin + new Vector2(6.5f, 5.99f));
            var northBehind = SampleRendered(map, GridOrigin + new Vector2(6.5f, 7.01f));

            bool ok;
            if (litSide == 0)
                ok = maxSouth > 0.05f && maxNorth == 0f && southRendered > 0.05f && northRendered <= 0.002f && northBehind <= 0.002f;
            else if (litSide == 1)
                ok = maxNorth > 0.05f && maxSouth == 0f && northRendered > 0.05f && southRendered <= 0.002f && southBehind <= 0.002f;
            else
                ok = (maxSouth > 0.05f) != (maxNorth > 0.05f) && (southRendered > 0.05f) != (northRendered > 0.05f);

            ok &= wallLum > 0.05f;
            Report($"wall {name}", ok,
                $"south={maxSouth:F3}/{southRendered:F3} north={maxNorth:F3}/{northRendered:F3} wall={wallLum:F3}");
            pass &= ok;
        }

        return pass;
    }

    // A 3x3 solid pillar in a room: the eight rim cells touch the floor and the centre
    // cell has only solid neighbours. All nine must be lit; the centre takes 55% of the
    // brightest rim cell, not black.
    private static bool CornerAndPillar()
    {
        const int w = 11;
        const int h = 11;
        var wall = Border(w, h);
        for (var y = 4; y <= 6; y++)
        {
            for (var x = 4; x <= 6; x++)
                wall[x, y] = true;
        }

        var frame = BuildFrame(wall, w, h, new LightSpec(new Vector2(2.0f, 5.5f), 8f, 1.5f));
        var map = new OptimizedLightmap();
        Run(map, frame);

        var unlit = 0;
        var rimMax = 0f;
        var centre = 0f;
        for (var y = 4; y <= 6; y++)
        {
            for (var x = 4; x <= 6; x++)
            {
                var lum = Lum(map, CellOf(map, GridOrigin + new Vector2(x + 0.5f, y + 0.5f)));
                if (lum <= 0f)
                    unlit++;
                if (x == 5 && y == 5)
                    centre = lum;
                else
                    rimMax = MathF.Max(rimMax, lum);
            }
        }

        var pass = unlit == 0 && centre > 0f && centre <= 0.55f * rimMax + 1e-3f;
        Report("pillar/corners", pass, $"unlit={unlit} centre={centre:F3} rimMax={rimMax:F3}");
        return pass;
    }

    // Light colours arrive in sRGB (content hex) and the GPU light shader converts them
    // with Color.FromSrgb; the CPU lightmap must produce linear channels or the light
    // comes out too bright and washed out. #FF8040: G must be linear(0.5) = 0.214, not 0.5.
    private static bool LinearLightColor()
    {
        const int w = 9;
        const int h = 9;
        var wall = Border(w, h);
        var tint = new Color(1f, 0.5f, 0.25f);
        var frame = BuildFrame(wall, w, h,
            new LightSpec(new Vector2(4.5f, 4.5f), 6f, 1f, true, tint));
        var map = new OptimizedLightmap();
        Run(map, frame);

        // One tile right of the light: squared distance is 1 + 1 = 2.
        var cell = CellOf(map, GridOrigin + new Vector2(5.5f, 4.5f));
        var b = cell * 3;
        var expectedG = 0.21404114f;
        var expectedB = 0.05087609f;
        var r = map.Accum[b];
        var g = map.Accum[b + 1] / MathF.Max(r, 1e-6f);
        var bl = map.Accum[b + 2] / MathF.Max(r, 1e-6f);
        var rendered = SampleRendered(map, GridOrigin + new Vector2(5.5f, 4.5f));
        var expectedLum = r * (0.2126f + 0.7152f * expectedG + 0.0722f * expectedB);
        var pass = r > 0.05f && MathF.Abs(g - expectedG) < 1e-3f && MathF.Abs(bl - expectedB) < 1e-3f &&
                   MathF.Abs(rendered - expectedLum) < 0.01f &&
                   Color.FromSrgb(new Color(1f, 1f, 1f)) is { R: 1f, G: 1f, B: 1f };
        Report("linear light color", pass,
            $"R={r:F3} G/R={g:F4} (want {expectedG:F4}) B/R={bl:F4} (want {expectedB:F4}) rendered={rendered:F3}");
        return pass;
    }

    private static bool[,] Border(int w, int h)
    {
        var wall = new bool[w, h];
        for (var x = 0; x < w; x++)
        {
            for (var y = 0; y < h; y++)
                wall[x, y] = x == 0 || y == 0 || x == w - 1 || y == h - 1;
        }

        return wall;
    }

    private static int Run(OptimizedLightmap map, Frame frame)
    {
        var times = new PhaseTimes();
        return map.RunFrame(frame, true, ref times);
    }

    private static Frame BuildFrame(bool[,] wall, int w, int h, params LightSpec[] lights)
    {
        var occluders = new List<Occluder>();
        for (var x = 0; x < w; x++)
        {
            for (var y = 0; y < h; y++)
            {
                if (!wall[x, y])
                    continue;

                var center = GridOrigin + new Vector2(x + 0.5f, y + 0.5f);
                occluders.Add(new Occluder
                {
                    Polygon = Box,
                    Transform = Matrix3x2.CreateTranslation(center),
                    WorldBounds = new Box2(center.X - 0.5f, center.Y - 0.5f, center.X + 0.5f, center.Y + 0.5f),
                });
            }
        }

        var data = new LightRenderData[lights.Length];
        for (var i = 0; i < lights.Length; i++)
        {
            var spec = lights[i];
            data[i] = new LightRenderData
            {
                Position = GridOrigin + spec.Position,
                Light = new PointLight
                {
                    Radius = spec.Radius,
                    Energy = spec.Energy,
                    Falloff = 6.8f,
                    Color = spec.LightColor ?? new Color(1f, 1f, 1f),
                    CastShadows = spec.CastShadows,
                },
            };
        }

        var halfW = w / 2f + 4f;
        var halfH = h / 2f + 4f;
        var viewCenter = GridOrigin + new Vector2(w / 2f, h / 2f);
        var view = new Box2(viewCenter.X - halfW, viewCenter.Y - halfH, viewCenter.X + halfW, viewCenter.Y + halfH);
        var bounds = view;
        foreach (var light in data)
        {
            var r = light.Light.Radius;
            bounds = bounds.Union(new Box2(light.Position.X - r, light.Position.Y - r,
                light.Position.X + r, light.Position.Y + r));
        }

        return new Frame
        {
            Bounds = bounds,
            Occluders = occluders.ToArray(),
            Lights = data,
            AlignOrigin = GridOrigin,
        };
    }

    // Mirrors the fragment shader: solid cells are flat, open cells interpolate open
    // neighbours only, from the 8-bit texture the engine uploads.
    private static float SampleRendered(OptimizedLightmap map, Vector2 world)
    {
        var gx = (world.X - map.Min.X) / map.Cell;
        var gy = (world.Y - map.Min.Y) / map.Cell;
        var ownX = Math.Clamp((int) MathF.Floor(gx), 0, map.Width - 1);
        var ownY = Math.Clamp((int) MathF.Floor(gy), 0, map.Height - 1);
        var own = Pixel(map, ownX, ownY);
        if (own.W > 0.5f)
            return LumRgb(own.X, own.Y, own.Z);

        var fx = gx - 0.5f;
        var fy = gy - 0.5f;
        var bx = (int) MathF.Floor(fx);
        var by = (int) MathF.Floor(fy);
        var tx = fx - bx;
        var ty = fy - by;

        var sum = Vector3.Zero;
        var weight = 0f;
        Add(bx, by, (1f - tx) * (1f - ty));
        Add(bx + 1, by, tx * (1f - ty));
        Add(bx, by + 1, (1f - tx) * ty);
        Add(bx + 1, by + 1, tx * ty);
        if (weight <= 1e-4f)
            return LumRgb(own.X, own.Y, own.Z);

        return LumRgb(sum.X / weight, sum.Y / weight, sum.Z / weight);

        void Add(int cx, int cy, float w)
        {
            if (w <= 0f)
                return;

            cx = Math.Clamp(cx, 0, map.Width - 1);
            cy = Math.Clamp(cy, 0, map.Height - 1);
            var c = Pixel(map, cx, cy);
            if (c.W > 0.5f)
                return;

            sum += new Vector3(c.X, c.Y, c.Z) * w;
            weight += w;
        }
    }

    // Plain bilinear sampling of the pixels ignoring the wall mask: what the old shader did
    // and what would leak the bright wall cell into the dark floor behind it.
    private static float SampleBilinear(OptimizedLightmap map, Vector2 world)
    {
        var gx = (world.X - map.Min.X) / map.Cell - 0.5f;
        var gy = (world.Y - map.Min.Y) / map.Cell - 0.5f;
        var bx = (int) MathF.Floor(gx);
        var by = (int) MathF.Floor(gy);
        var tx = gx - bx;
        var ty = gy - by;

        float At(int cx, int cy)
        {
            cx = Math.Clamp(cx, 0, map.Width - 1);
            cy = Math.Clamp(cy, 0, map.Height - 1);
            var c = Pixel(map, cx, cy);
            return LumRgb(c.X, c.Y, c.Z);
        }

        return (At(bx, by) * (1f - tx) + At(bx + 1, by) * tx) * (1f - ty) +
               (At(bx, by + 1) * (1f - tx) + At(bx + 1, by + 1) * tx) * ty;
    }

    private static Vector4 Pixel(OptimizedLightmap map, int x, int y)
    {
        // Pixels are uploaded top row first; grid row 0 is the world bottom.
        var p = map.Pixels[(map.Height - 1 - y) * map.Width + x];
        return new Vector4(p.R / 255f, p.G / 255f, p.B / 255f, p.A / 255f);
    }

    private static bool TouchesWall(bool[,] wall, int w, int h, int x, int y)
    {
        for (var dy = -1; dy <= 1; dy++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                var nx = x + dx;
                var ny = y + dy;
                if (nx >= 0 && ny >= 0 && nx < w && ny < h && wall[nx, ny])
                    return true;
            }
        }

        return false;
    }

    private static Vector2 CellCenter(OptimizedLightmap map, int index)
    {
        var x = index % map.Width;
        var y = index / map.Width;
        return map.Min + new Vector2((x + 0.5f) * map.Cell, (y + 0.5f) * map.Cell);
    }

    private static (int X, int Y) Tile(Vector2 world) =>
        ((int) MathF.Floor(world.X - GridOrigin.X), (int) MathF.Floor(world.Y - GridOrigin.Y));

    private static int CellOf(OptimizedLightmap map, Vector2 world)
    {
        var x = (int) MathF.Floor((world.X - map.Min.X) / map.Cell);
        var y = (int) MathF.Floor((world.Y - map.Min.Y) / map.Cell);
        return y * map.Width + x;
    }

    private static float Lum(OptimizedLightmap map, int index)
    {
        var b = index * 3;
        var a = map.Accum;
        return 0.2126f * a[b] + 0.7152f * a[b + 1] + 0.0722f * a[b + 2];
    }

    private static float LumRgb(float r, float g, float b) => 0.2126f * r + 0.7152f * g + 0.0722f * b;

    private static void Report(string name, bool pass, string detail)
    {
        Console.WriteLine($"  {(pass ? "OK  " : "FAIL")} {name,-20} {detail}");
    }
}
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Microsoft.Xna.Framework;
using Rockwall2.Editor.Common.Input;
using Rockwall2.Editor.Mapper;
using Rockwall2.Views;
using System;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Rockwall2.Editor.Common.Utils;

/// <summary>
/// Scripted editor runs with nobody at the keyboard: the editor's equivalent of the game's
/// -autotest (docs/autotest.md, "Editor"). It opens the editor with a given config, places the
/// window, loads a map, poses the camera, selects an entity, saves the 3D/2D views and the
/// inspector as PNGs, and quits. It never reads the hardware mouse or keyboard and never moves
/// the cursor; it only drives the same calls the UI does.
///
///   Rockwall2.exe -config file.json [-display crt|x,y,w,h] [-map name|path.rok]
///                 [-camera x y z yaw pitch] [-select targetname] [-frames n]
///                 [-shot out.png] [-inspect out.png] [-quit]
///                 [-importmodel in.fbx out.ccmdl]... [-importanims model.ccmdl dir]...
///                 [-importblend file.blend out.ccmdl [collection]]...
///
/// -importmodel runs the model editor's FBX import and saves a .ccmdl, the same calls as File >
/// Import and Save Model As. A bodygroup named "<part>__<material>" gets that material.
/// -importanims opens a .ccmdl and merges every dir/anim_<name>.fbx into it as animation <name>
/// (replacing one of the same name), the same call as Import from Blender's animations; then saves.
/// -importblend is Model > Import from Blender in Full mode, keeping what the model editor set up on an
/// existing out.ccmdl (ImportBlend); the way every model comes into the game (docs/asset-pipeline.md).
/// </summary>
public static class EditorAutotest
{
    public static bool Active { get; private set; }

    static string configPath, mapArg, displaySpec, shotPath, windowShotPath, inspectPath, selectName, clickLinkLabel;
    static float[] camera;
    static string pickLinkLabel;
    static int settleFrames = 30;
    static bool quit, pickDrawn, runCamera;
    static int exitCode;
    static readonly System.Collections.Generic.List<(string fbx, string ccmdl)> imports = new();
    static readonly System.Collections.Generic.List<(string ccmdl, string dir)> animImports = new();
    static readonly System.Collections.Generic.List<(string blend, string ccmdl, string collection)> blendImports = new();

    public static void ParseArgs(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : "";
            switch (args[i])
            {
                case "-config": configPath = Next(); Active = true; break;
                case "-display": displaySpec = Next(); break;
                case "-map": mapArg = Next(); break;
                case "-select": selectName = Next(); break;
                case "-clicklink": clickLinkLabel = Next(); break;
                case "-runcamera": runCamera = true; break;
                case "-runargs": MapTools.ExtraRunArgs = Next(); break;
                case "-picklink": pickLinkLabel = Next(); break;
                case "-frames": settleFrames = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "-shot": shotPath = Next(); break;
                case "-shotwindow": windowShotPath = Next(); break;
                case "-inspect": inspectPath = Next(); break;
                case "-quit": quit = true; break;
                case "-importmodel": imports.Add((Next(), Next())); break;
                case "-importanims": animImports.Add((Next(), Next())); break;
                case "-importblend":
                    string blend = Next(), outModel = Next();
                    blendImports.Add((blend, outModel, i + 1 < args.Length && !args[i + 1].StartsWith("-") ? args[++i] : null));
                    break;
                case "-camera":
                    camera = new float[5];
                    for (int c = 0; c < 5; c++) camera[c] = float.Parse(Next(), CultureInfo.InvariantCulture);
                    break;
            }
        }
    }

    static void ImportAnims(string ccmdl, string dir)
    {
        string path = Path.GetFullPath(ccmdl);
        Model.Utils.ModelEditorData.ActivePath = path;
        Model.Utils.ModelEditorData.ActiveModel = CCMDLWriter.LoadFromCCMDL(File.ReadAllBytes(path), EditorHost.Instance.GraphicsDevice);
        var anims = Directory.GetFiles(Path.GetFullPath(dir), "anim_*.fbx")
            .Select(f => (name: Path.GetFileNameWithoutExtension(f).Substring(5), path: f)).ToList();
        Model.Utils.ModelEditorData.ImportFromBlendAnimations(anims, anims.Select(a => a.name).ToList());
        // the game plays sequences, not raw animations: give each new animation a plain one, as the editor's Sequences panel would
        var model = Model.Utils.ModelEditorData.ActiveModel;
        foreach (var (name, _) in anims)
            if (!model.Sequences.Any(q => q.Name == name))
                model.Sequences.Add(new Chisel.Models.CModel.CSequence { Name = name, Root = new Chisel.Models.BlendSource { Type = Chisel.Models.BlendSourceType.Clip, AnimationName = name } });
        FileHandler.SaveModel(path);
        Console.WriteLine($"autotest: merged {anims.Count} animations into {ccmdl} ({Model.Utils.ModelEditorData.ActiveModel.Animations.Count} now)");
    }

    static void ImportModel(string fbx, string ccmdl)
    {
        Model.Utils.ModelEditorData.NewModelFile();
        Model.Utils.ModelEditorData.ImportFBXFile(Path.GetFullPath(fbx));
        MapBodygroupMaterials();
        FileHandler.SaveModel(Path.GetFullPath(ccmdl));
        Console.WriteLine($"autotest: imported {fbx} -> {ccmdl} ({Model.Utils.ModelEditorData.ActiveModel.Bodygroups.Count} bodygroups)");
    }

    /// <summary>A bodygroup named "&lt;part&gt;__&lt;material&gt;" gets that material; returns how many found none.</summary>
    static int MapBodygroupMaterials()
    {
        int missing = 0;
        foreach (var bg in Model.Utils.ModelEditorData.ActiveModel.Bodygroups)
        {
            int cut = bg.Name.IndexOf("__", StringComparison.Ordinal);
            if (cut < 0) continue;
            string mat = bg.Name[(cut + 2)..];
            // by the loaded list: MapperView.LoadAllExternalGameData empties MaterialNameToIndex
            int id = Array.FindIndex(Rockwall.GlobalMapData.LoadedMaterials ?? [], m => m.Name == mat);
            if (id >= 0) bg.MaterialID = id;
            else { Console.WriteLine($"autotest: no material {mat} for {bg.Name}"); missing++; }
        }
        return missing;
    }

    /// <summary>
    /// -importblend: File > Import from Blender in Full mode (ModelImporter.ImportFromBlender), then the
    /// bodygroup materials as -importmodel maps them. What was set up in the model editor on an existing
    /// out.ccmdl (sequences, attachment points, IK chains) is carried over by name; the .blend's
    /// "&lt;name&gt;.rockwall.json" beside it (optional) names sequences and attachments a new model starts
    /// with; every animation left without a sequence gets a plain one (as -importanims). Then it saves.
    /// </summary>
    static void ImportBlend(string blend, string ccmdl, string collection)
    {
        string blendPath = Path.GetFullPath(blend), outPath = Path.GetFullPath(ccmdl);
        var gd = EditorHost.Instance.GraphicsDevice;
        var old = File.Exists(outPath) ? CCMDLWriter.LoadFromCCMDL(File.ReadAllBytes(outPath), gd) : null;
        if (Model.Utils.BlenderDetector.BlenderExePath == null) { Fail("importblend: Blender not found"); return; }

        var (meshFbx, animFbxes, shapeKeys) = Model.Utils.BlenderConverter.Export(blendPath, Model.Utils.BlenderDetector.BlenderExePath, collection);
        try
        {
            Model.Utils.ModelEditorData.NewModelFile();
            Model.Utils.ModelEditorData.ImportFromBlendFull(meshFbx, animFbxes, shapeKeys);
        }
        finally { Model.Utils.BlenderConverter.Cleanup(meshFbx); }
        var model = Model.Utils.ModelEditorData.ActiveModel;
        int missing = MapBodygroupMaterials();
        var anims = model.Animations.Select(a => a.Name).ToHashSet();
        bool Playable(Chisel.Models.BlendSource s) => s == null || (s.Type switch
        {
            Chisel.Models.BlendSourceType.Clip => anims.Contains(s.AnimationName),
            Chisel.Models.BlendSourceType.Blend1D => s.Entries1D.All(e => Playable(e.Source)),
            _ => s.Entries2D.All(e => Playable(e.Source)),
        });
        var dropped = new System.Collections.Generic.List<string>();
        void AddSequence(Chisel.Models.CModel.CSequence q)
        {
            if (model.Sequences.Any(s => s.Name == q.Name)) return;
            if (Playable(q.Root)) model.Sequences.Add(q); else dropped.Add("sequence " + q.Name);
        }
        void AddAttachment(string name, string bone, Microsoft.Xna.Framework.Matrix offset)
        {
            if (model.AttachmentPoints.Any(a => a.Name == name)) return;
            int id = model.Bones.FindIndex(b => b.Name == bone);
            if (id >= 0) model.AttachmentPoints.Add(new Chisel.Models.CModel.CAttachmentPoint { Name = name, BoneID = id, Offset = offset });
            else dropped.Add($"attachment {name} (no bone {bone})");
        }

        if (old != null)
        {
            // a part keeps the material picked for it in the editor, unless its name says one
            foreach (var bg in model.Bodygroups)
                if (!bg.Name.Contains("__") && old.FindBodygroup(bg.Name) is { } was) bg.MaterialID = was.MaterialID;
            foreach (var q in old.Sequences) AddSequence(q);
            foreach (var a in old.AttachmentPoints)
                if (a.BoneID >= 0 && a.BoneID < old.Bones.Count) AddAttachment(a.Name, old.Bones[a.BoneID].Name, a.Offset);
            foreach (var c in old.IKChains)
                if (model.Bones.Any(b => b.Name == c.EndBoneName)) model.IKChains.Add(c);
                else dropped.Add($"IK chain {c.ChainName} (no bone {c.EndBoneName})");
        }
        string sidecar = Path.ChangeExtension(blendPath, ".rockwall.json");
        if (File.Exists(sidecar))
        {
            var setup = System.Text.Json.JsonSerializer.Deserialize<BlendSetup>(File.ReadAllText(sidecar),
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true, IncludeFields = true });
            foreach (var q in setup?.Sequences ?? []) AddSequence(q);
            foreach (var a in setup?.Attachments ?? []) AddAttachment(a.Name, a.Bone, Microsoft.Xna.Framework.Matrix.Identity);
        }
        foreach (var name in model.Animations.Select(a => a.Name))
            AddSequence(new Chisel.Models.CModel.CSequence { Name = name, Root = new Chisel.Models.BlendSource { Type = Chisel.Models.BlendSourceType.Clip, AnimationName = name } });
        if (model.IKChains.Count > 0 && model.FindAnimation("bindpose") != null) model.ResolveIKChains();

        Directory.CreateDirectory(Path.GetDirectoryName(outPath));
        FileHandler.SaveModel(outPath);
        Console.WriteLine($"autotest: importblend {blend} -> {ccmdl}: {model.Bones.Count} bones, {model.Animations.Count} animations, " +
                          $"sequences [{string.Join(", ", model.Sequences.Select(s => s.Name))}], attachments [{string.Join(", ", model.AttachmentPoints.Select(a => a.Name))}], " +
                          $"{model.IKChains.Count} IK chains, bodygroups [{string.Join(", ", model.Bodygroups.Select(b => $"{b.Name}={MaterialName(b.MaterialID)}"))}]");
        foreach (var d in dropped) Console.WriteLine($"autotest: importblend: not carried over: {d}");
        if (missing > 0) Fail($"importblend: {missing} bodygroups found no material (build the game first)");
    }

    static string MaterialName(int id)
    {
        var mats = Rockwall.GlobalMapData.LoadedMaterials;
        return mats != null && id >= 0 && id < mats.Length ? mats[id].Name : "?";
    }

    class BlendSetup
    {
        public System.Collections.Generic.List<Chisel.Models.CModel.CSequence> Sequences { get; set; }
        public System.Collections.Generic.List<BlendAttachment> Attachments { get; set; }
    }
    class BlendAttachment { public string Name { get; set; } public string Bone { get; set; } }

    /// <summary>Loads the config named on the command line instead of showing the start window.</summary>
    public static bool LoadConfig()
    {
        if (!File.Exists(configPath))
        {
            Console.Error.WriteLine($"autotest: config not found: {configPath}");
            return false;
        }
        ConfigManager.LoadConfig(configPath);
        return true;
    }

    /// <summary>
    /// Positions the main window before it is shown. "crt" is the first 1024x768 display at
    /// virtual (-1024,540); "x,y,w,h" is explicit. The window never activates, so it steals no focus.
    /// </summary>
    public static void PrepareWindow(Window window)
    {
        window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        if (TryGetPlacement(out int x, out int y, out _, out _)) window.Position = new PixelPoint(x, y);
    }

    /// <summary>After the window's XAML has loaded (it asks for Maximized): normal state, at the display.</summary>
    public static void PlaceWindow(Window window)
    {
        if (!TryGetPlacement(out int x, out int y, out int w, out int h)) return;
        window.WindowState = WindowState.Normal;
        window.Position = new PixelPoint(x, y);
        window.Width = w;
        window.Height = h;
    }

    static bool TryGetPlacement(out int x, out int y, out int w, out int h)
    {
        x = -1024; y = 540; w = 1024; h = 768;
        if (string.IsNullOrEmpty(displaySpec)) return false;
        if (displaySpec.Equals("crt", StringComparison.OrdinalIgnoreCase)) return true;
        var p = displaySpec.Split(',');
        if (p.Length != 4) return false;
        x = int.Parse(p[0]); y = int.Parse(p[1]); w = int.Parse(p[2]); h = int.Parse(p[3]);
        return true;
    }

    /// <summary>Runs the script once the main window is up: a small state machine on the UI timer.</summary>
    public static void Begin(MainWindow main)
    {
        int stage = 0;
        int frameMark = 0;
        EntityInspectorWindow inspector = null;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (_, _) =>
        {
            try
            {
                switch (stage)
                {
                    case 0: // wait for the viewport and the game data
                        if (MapperView.Instance == null || GlobalEditorData.RegisteredClassnames == null || MapperView.FrameCount < 2) return;
                        if (!string.IsNullOrEmpty(mapArg))
                        {
                            string path = ResolveMap(mapArg);
                            MapTools.LoadMap(File.ReadAllText(path));
                            MapTools.ActivePath = path;
                            Console.WriteLine($"autotest: loaded {path}");
                        }
                        foreach (var (fbx, ccmdl) in imports) ImportModel(fbx, ccmdl);
                        foreach (var (ccmdl, dir) in animImports) ImportAnims(ccmdl, dir);
                        foreach (var (blend, ccmdl, collection) in blendImports)
                        {
                            // one model that won't import (a mesh Rockwall can't read) is reported, not the end of the run
                            try { ImportBlend(blend, ccmdl, collection); }
                            catch (Exception e) { Fail($"importblend {blend}: not imported: {e.GetType().Name}: {e.Message}"); }
                        }
                        if (camera != null) Viewport3DCamera.SetPose(new Vector3(camera[0], camera[1], camera[2]), camera[3], camera[4]);
                        if (!string.IsNullOrEmpty(selectName))
                        {
                            int index = Array.FindIndex(MapTools.Entities, e => e.Name == selectName);
                            if (index < 0) Fail($"no entity named {selectName}");
                            else
                            {
                                Toolbelt.SelectedObjects.Clear();
                                Toolbelt.SelectedObjects.Add(new EntityMoveable(index));
                            }
                        }
                        frameMark = MapperView.FrameCount;
                        stage = 1;
                        return;

                    case 1: // let it settle, then save the viewports
                        if (MapperView.FrameCount < frameMark + settleFrames) return;
                        if (!string.IsNullOrEmpty(clickLinkLabel))
                        {
                            // The same selection a click on the link makes (links exist once a frame has drawn).
                            var link = Mapper.Utils.EntityLinks.Links.FirstOrDefault(l => l.Label == clickLinkLabel);
                            if (link == null) Fail($"no link labelled {clickLinkLabel}; links: {string.Join(", ", Mapper.Utils.EntityLinks.Links.Select(l => l.Label))}");
                            else
                            {
                                Mapper.Utils.EntityLinks.SelectEnds(link, additive: false);
                                Console.WriteLine($"autotest: clicklink {link.Label}: {link.From.Name} > {link.To.Name}, selected {Toolbelt.SelectedObjects.Count}");
                            }
                        }
                        if (!string.IsNullOrEmpty(pickLinkLabel) && !pickDrawn)
                        {
                            // Project the link's middle into the perspective viewport, then cast the 3D view's pick ray
                            // back through that pixel the way the selection tool does, and see what the ray finds.
                            var links = Mapper.Utils.EntityLinks.Links;
                            var link = links.FirstOrDefault(l => l.Label == pickLinkLabel);
                            if (link == null) Fail($"no link labelled {pickLinkLabel}");
                            else
                            {
                                var vp = Mapper.ViewportManagement.ViewportManager.Perspective;
                                var gd = App.Host.GraphicsDevice;
                                var saved = gd.Viewport;
                                gd.Viewport = new Microsoft.Xna.Framework.Graphics.Viewport(vp.PixelRect);
                                var px = gd.Viewport.Project((link.A + link.B) * 0.5f, vp.ProjectionMatrix, vp.ViewMatrix, vp.WorldMatrix);
                                gd.Viewport = saved;
                                var ray = vp.ScreenToRay(new Vector2(px.X, px.Y), gd);
                                int hit = Mapper.Utils.EntityLinks.Raycast(ray, t => 0.012f * t, out float dist);
                                Console.WriteLine(hit == -1
                                    ? $"autotest: picklink {pickLinkLabel} at pixel {px.X:0},{px.Y:0}: none"
                                    : $"autotest: picklink {pickLinkLabel} at pixel {px.X:0},{px.Y:0}: hit {links[hit].Label} ({links[hit].From.Name} > {links[hit].To.Name}) at {dist:0.00}");
                                if (hit == -1 || links[hit] != link) Fail("picklink did not find the link it aimed at");
                                else Mapper.Utils.EntityLinks.Highlighted = hit;
                            }
                            // let the highlight draw before the shot
                            pickDrawn = true; frameMark = MapperView.FrameCount; settleFrames = 5; return;
                        }
                        if (!string.IsNullOrEmpty(shotPath))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(shotPath)));
                            if (((AvaloniaInside.MonoGame.MonoGameControl)main.GameView).SaveFrame(shotPath))
                                Console.WriteLine($"autotest: shot {shotPath}");
                            else Fail("no frame to save");
                        }
                        if (!string.IsNullOrEmpty(windowShotPath))
                        {
                            // The whole editor window (toolbars, status bar), not just the viewports.
                            RenderVisual(main, windowShotPath);
                            Console.WriteLine($"autotest: window {windowShotPath}");
                        }
                        if (!string.IsNullOrEmpty(inspectPath))
                        {
                            var refs = Toolbelt.SelectedObjects.OfType<EntityMoveable>().Select(m => MapTools.Entities[m.entity]).ToList();
                            if (refs.Count == 0) Fail("inspect: nothing selected");
                            else
                            {
                                inspector = new EntityInspectorWindow(refs) { ShowActivated = false };
                                inspector.Show(main);
                            }
                        }
                        frameMark = MapperView.FrameCount;
                        stage = 2;
                        return;

                    case 2: // give the inspector a few frames to lay out, then render it
                        if (MapperView.FrameCount < frameMark + 10) return;
                        if (runCamera)
                        {
                            // Compile and launch the game at the camera (Ctrl+R); blocks until the game exits,
                            // so pair it with -runargs "-autotest <script>" whose script quits.
                            MapTools.BuildMap(true, atCamera: true);
                            Console.WriteLine($"autotest: runcamera {MapTools.LastRunCommand}");
                            if (string.IsNullOrEmpty(MapTools.LastRunCommand)) Fail("runcamera: the game was not launched (compile failed or map unsaved)");
                        }
                        if (inspector != null)
                        {
                            if (RenderVisual(inspector, inspectPath)) Console.WriteLine($"autotest: inspector {inspectPath}");
                            else Fail("inspector has no size");
                            inspector.Close();
                        }
                        stage = 3;
                        return;

                    case 3:
                        timer.Stop();
                        if (quit)
                        {
                            Console.WriteLine($"autotest: done, exit {exitCode}");
                            Environment.Exit(exitCode);
                        }
                        return;
                }
            }
            catch (Exception e)
            {
                timer.Stop();
                Console.Error.WriteLine($"autotest: {e}");
                Environment.Exit(1);
            }
        };
        timer.Start();
    }

    static bool RenderVisual(Window window, string path)
    {
        var size = new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height);
        if (size.Width <= 0 || size.Height <= 0) return false;
        using var rtb = new RenderTargetBitmap(size);
        rtb.Render(window);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
        rtb.Save(path);
        return true;
    }

    static void Fail(string message)
    {
        Console.Error.WriteLine($"autotest: {message}");
        exitCode = 1;
    }

    static string ResolveMap(string arg)
    {
        if (File.Exists(arg)) return Path.GetFullPath(arg);
        string inWorking = Path.Combine(GlobalEditorData.WorkingDirectory, "Maps", Path.ChangeExtension(arg, "rok"));
        if (File.Exists(inWorking)) return inWorking;
        throw new FileNotFoundException($"map not found: {arg}");
    }
}

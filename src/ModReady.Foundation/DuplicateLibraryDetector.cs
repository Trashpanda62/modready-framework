// ModReady.Foundation -- DuplicateLibraryDetector
//
// v1.2.2: warns when a SECOND copy of one of the four shared libraries
// (Harmony, UIExtenderEx, ButterLib, MCM) is active next to ModReady's own.
//
// Requested by several players: two copies of the same library in one
// game are a classic source of crashes and "settings do not save" reports,
// and the player has no way to see it. This scan reads module folders on
// disk (read-only), so it works at the main menu without touching the
// engine. It never changes any file outside ModReady's own report files.
//
// What counts as a second copy (ACTIVE = shown in game):
//   1. The same module id installed twice, for example ModReady's
//      Bannerlord.Harmony in Modules\ and another Bannerlord.Harmony in the
//      Steam Workshop folder.
//   2. Another enabled mod that lists its own copy of a library DLL in its
//      SubModule.xml (so the engine loads that copy).
// What is only a NOTE (runtime.log + report file, no pop-up):
//   3. Another mod that merely carries the DLL in its bin folder without
//      loading it through SubModule.xml. Very common and usually harmless.
//
// Never flagged: ModReady's own modules (by id, by ModReady.* id prefix, and
// by the ModReady.*.dll files they carry), vanilla modules, disabled mods,
// and a setup where the official BUTR copy is simply absent.
//
// Original work. MIT, copyright 2026 Trashpanda62.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;

namespace ModReady.Foundation;

public enum DuplicateKind
{
    /// <summary>Same module id present in two folders. Active.</summary>
    SameModuleTwice,
    /// <summary>Another enabled mod loads its own copy through its SubModule.xml. Active.</summary>
    OtherModuleLoadsOwnCopy,
    /// <summary>Another mod only carries the DLL. Note only.</summary>
    BundledCopyNote,
}

public sealed class DuplicateLibraryFinding
{
    public string Library = "";
    public DuplicateKind Kind;
    public bool IsActive => Kind != DuplicateKind.BundledCopyNote;
    public string ModuleId = "";
    public string ModuleName = "";
    public string Folder = "";
    public string DllName = "";
    public string DllVersion = "";
    public string KeepFolder = "";
    public string KeepVersion = "";
    /// <summary>One sentence: what was found.</summary>
    public string Summary = "";
    /// <summary>One sentence: which one to turn off / remove.</summary>
    public string Action = "";
    /// <summary>Short forms for the in-game pop-up (no full paths).</summary>
    public string Short = "";
    public string ShortAction = "";
}

public static class DuplicateLibraryDetector
{
    private const string Tag = "DuplicateLibrary";
    private const string ReportFile = "duplicate-libraries.log";
    private const string AckFile = "duplicate-warning-ack.txt";

    private sealed class LibDef
    {
        public string Name = "";
        public string ModuleId = "";
        public string[] Dlls = Array.Empty<string>();
    }

    private static readonly LibDef[] Libs =
    {
        new LibDef { Name = "Harmony",      ModuleId = "Bannerlord.Harmony",         Dlls = new[] { "0Harmony.dll", "Bannerlord.Harmony.dll" } },
        new LibDef { Name = "UIExtenderEx", ModuleId = "Bannerlord.UIExtenderEx",    Dlls = new[] { "Bannerlord.UIExtenderEx.dll" } },
        new LibDef { Name = "ButterLib",    ModuleId = "Bannerlord.ButterLib",       Dlls = new[] { "Bannerlord.ButterLib.dll" } },
        new LibDef { Name = "MCM",          ModuleId = "Bannerlord.MBOptionScreen",  Dlls = new[] { "MCMv5.dll" } },
    };

    private sealed class FoundDll
    {
        public string Path = "";
        public string Version = "";
    }

    private sealed class ModInfo
    {
        public string Id = "";
        public string Name = "";
        public string Version = "";
        public string Folder = "";
        public int Order;
        public bool IsModReadyBuilt;
        public HashSet<string> Listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, FoundDll> Dlls = new Dictionary<string, FoundDll>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Active findings from the most recent RunAndReport (for the in-game pop-up).</summary>
    public static IReadOnlyList<DuplicateLibraryFinding> LastActive { get; private set; } = new List<DuplicateLibraryFinding>();

    /// <summary>True once RunAndReport has finished this session.</summary>
    public static bool HasRun { get; private set; }

    // ------------------------------------------------------------------
    // Entry point used at the main menu
    // ------------------------------------------------------------------

    public static List<DuplicateLibraryFinding> RunAndReport()
    {
        var all = new List<DuplicateLibraryFinding>();
        try
        {
            var roots = ResolveRoots();
            DiagLog.Log(Tag, "scan: " + roots.Count + " module root(s): " + string.Join(" ; ", roots));
            HashSet<string>? enabled = null;
            try { enabled = IncompatibleModDetector.GetEnabledModsFromLauncherData(); } catch { }
            all = Scan(roots, enabled);

            var active = all.Where(f => f.IsActive).ToList();
            foreach (var f in all)
            {
                DiagLog.Log(Tag, (f.IsActive ? "[DUPLICATE] " : "[note] ") + f.Summary + " " + f.Action);
            }
            if (active.Count == 0)
                DiagLog.Log(Tag, "no second copy of Harmony, UIExtenderEx, ButterLib or MCM is active.");
            else
                DiagLog.Log(Tag, active.Count + " second cop" + (active.Count == 1 ? "y" : "ies") + " active. See " + ReportFile + ".");

            LastActive = active;
            WriteReport(all);
            HasRun = true;
        }
        catch (Exception ex)
        {
            try { DiagLog.LogCaught(Tag, "RunAndReport", ex); } catch { }
            HasRun = true;
        }
        return all;
    }

    // ------------------------------------------------------------------
    // Pure scan (testable)
    // ------------------------------------------------------------------

    public static List<DuplicateLibraryFinding> Scan(IEnumerable<string> roots, ISet<string>? enabledIds)
    {
        var result = new List<DuplicateLibraryFinding>();
        var mods = DiscoverModules(roots);

        // When LauncherData.xml could not be read we do not know what is enabled.
        // Then only the "same module id installed twice" check runs; the checks
        // that depend on a mod being enabled are skipped instead of guessing.
        bool enabledKnown = enabledIds != null && enabledIds.Count > 0;
        bool IsEnabled(ModInfo m) =>
            !enabledKnown || enabledIds!.Any(e => string.Equals(e, m.Id, StringComparison.OrdinalIgnoreCase));

        var canonicalIds = new HashSet<string>(Libs.Select(l => l.ModuleId), StringComparer.OrdinalIgnoreCase);

        foreach (var lib in Libs)
        {
            // 1. Same module id in more than one folder.
            var same = mods.Where(m => string.Equals(m.Id, lib.ModuleId, StringComparison.OrdinalIgnoreCase)).ToList();
            ModInfo? keep = null;
            if (same.Count > 0 && IsEnabled(same[0]))
            {
                keep = same
                    .OrderByDescending(m => m.IsModReadyBuilt)
                    .ThenByDescending(m => ParseVersion(m.Version))
                    .ThenBy(m => m.Order)
                    .First();
                foreach (var extra in same.Where(m => !ReferenceEquals(m, keep)))
                {
                    result.Add(new DuplicateLibraryFinding
                    {
                        Library = lib.Name,
                        Kind = DuplicateKind.SameModuleTwice,
                        ModuleId = extra.Id,
                        ModuleName = extra.Name,
                        Folder = extra.Folder,
                        DllName = lib.Dlls[lib.Dlls.Length - 1],
                        DllVersion = extra.Version,
                        KeepFolder = keep.Folder,
                        KeepVersion = keep.Version,
                        Summary = lib.Name + " is installed twice: " + Describe(keep) + " at \"" + keep.Folder + "\" and "
                                  + Describe(extra) + " at \"" + extra.Folder + "\".",
                        Action = "Turn off the second copy: unsubscribe it in the Steam Workshop or delete the folder \""
                                 + extra.Folder + "\". Keep \"" + keep.Folder + "\".",
                        Short = lib.Name + " is installed twice. Keep: " + Describe(keep) + " (" + Place(keep) + "). Extra: " + Describe(extra) + " (" + Place(extra) + ").",
                        ShortAction = IsWorkshopFolder(extra.Folder)
                            ? "Unsubscribe from the extra Steam Workshop item (" + Place(extra) + ")."
                            : "Delete the extra " + Place(extra) + " from Modules.",
                    });
                }
            }

            // 2 + 3. Another module with its own copy of the library. Only when a
            // library module is really installed and enabled: with no ModReady or
            // BUTR copy present, a mod's own copy is the only copy.
            if (keep == null || !enabledKnown) continue;
            string keepVersion = keep.Version;
            foreach (var m in mods)
            {
                if (canonicalIds.Contains(m.Id)) continue;
                if (m.IsModReadyBuilt || IncompatibleModDetector.IsModReadyOwnedId(m.Id)) continue;
                if (!IsEnabled(m)) continue;

                foreach (var dllName in lib.Dlls)
                {
                    if (!m.Dlls.TryGetValue(dllName, out var found)) continue;
                    bool listed = m.Listed.Contains(dllName);
                    var ver = string.IsNullOrEmpty(found.Version) ? "unknown version" : "version " + found.Version;
                    if (listed)
                    {
                        result.Add(new DuplicateLibraryFinding
                        {
                            Library = lib.Name,
                            Kind = DuplicateKind.OtherModuleLoadsOwnCopy,
                            ModuleId = m.Id,
                            ModuleName = m.Name,
                            Folder = m.Folder,
                            DllName = dllName,
                            DllVersion = found.Version,
                            KeepFolder = keep.Folder,
                            KeepVersion = keepVersion,
                            Summary = "The mod \"" + m.Name + "\" (" + m.Id + ") loads its own copy of " + lib.Name + " (" + dllName + ", " + ver + ")"
                                      + " while " + (keep.IsModReadyBuilt ? "ModReady" : "the installed library module") + " provides " + lib.Name + " " + keepVersion + ".",
                            Action = "Turn off \"" + m.Name + "\" in the launcher, or ask its author to stop shipping " + dllName + ".",
                            Short = "The mod \"" + m.Name + "\" loads its own copy of " + lib.Name + " (" + dllName + ", " + ver + ").",
                            ShortAction = "Turn off \"" + m.Name + "\" in the launcher, or ask its author to stop shipping " + dllName + ".",
                        });
                    }
                    else
                    {
                        result.Add(new DuplicateLibraryFinding
                        {
                            Library = lib.Name,
                            Kind = DuplicateKind.BundledCopyNote,
                            ModuleId = m.Id,
                            ModuleName = m.Name,
                            Folder = m.Folder,
                            DllName = dllName,
                            DllVersion = found.Version,
                            KeepFolder = keep.Folder,
                            KeepVersion = keepVersion,
                            Summary = "The mod \"" + m.Name + "\" (" + m.Id + ") carries " + dllName + " (" + ver + ") in its folder but does not load it itself.",
                            Action = "Usually harmless. Only if you see crashes, turn off \"" + m.Name + "\".",
                        });
                    }
                }
            }
        }
        return result;
    }

    private static bool IsWorkshopFolder(string folder) =>
        folder.IndexOf("workshop", StringComparison.OrdinalIgnoreCase) >= 0 && folder.IndexOf("261550", StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>Short place name for the pop-up: "Workshop item 123" or "folder Name".</summary>
    private static string Place(ModInfo m)
    {
        var leaf = Path.GetFileName(m.Folder.TrimEnd(new[] { (char)92, '/' }));
        return IsWorkshopFolder(m.Folder) ? "Steam Workshop item " + leaf : "folder " + leaf;
    }

    private static string Describe(ModInfo m)
    {
        var who = m.IsModReadyBuilt ? "the ModReady copy" : "a copy not built by ModReady";
        var ver = string.IsNullOrEmpty(m.Version) ? "" : " " + m.Version;
        return who + ver;
    }

    private static Version ParseVersion(string? v)
    {
        try
        {
            var s = (v ?? "").Trim().TrimStart('v', 'V');
            if (Version.TryParse(s, out var parsed)) return parsed;
        }
        catch { }
        return new Version(0, 0);
    }

    // ------------------------------------------------------------------
    // Module discovery
    // ------------------------------------------------------------------

    private static List<ModInfo> DiscoverModules(IEnumerable<string> roots)
    {
        var mods = new List<ModInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int order = 0;
        foreach (var root in roots)
        {
            try
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                bool workshopRoot = root.IndexOf("workshop", StringComparison.OrdinalIgnoreCase) >= 0
                    && root.IndexOf("261550", StringComparison.OrdinalIgnoreCase) >= 0;
                foreach (var folder in CandidateFolders(root, workshopRoot))
                {
                    string full;
                    try { full = Path.GetFullPath(folder).TrimEnd('\\', '/'); } catch { continue; }
                    if (!seen.Add(full)) continue;
                    var info = ReadModule(full);
                    if (info == null) continue;
                    info.Order = order++;
                    mods.Add(info);
                }
            }
            catch { /* one bad root must not stop the scan */ }
        }
        // A junction or symlink that points at another scanned folder is the same
        // install, not a second copy. Drop the link, keep the real folder.
        var linked = mods.Where(m => IsReparsePoint(m.Folder)).ToList();
        foreach (var link in linked)
        {
            var sig = SubModuleSignature(link.Folder);
            if (sig != null && mods.Any(m => !ReferenceEquals(m, link) && !IsReparsePoint(m.Folder) && SubModuleSignature(m.Folder) == sig))
                mods.Remove(link);
        }
        return mods;
    }

    /// <summary>A root is either a module folder itself, a folder of modules, or a Workshop folder of items.</summary>
    private static bool IsReparsePoint(string folder)
    {
        try { return (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    private static string? SubModuleSignature(string folder)
    {
        try
        {
            var bytes = File.ReadAllBytes(Path.Combine(folder, "SubModule.xml"));
            var sb = new StringBuilder();
            using (var sha = System.Security.Cryptography.SHA256.Create())
                foreach (var b in sha.ComputeHash(bytes)) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
        catch { return null; }
    }

    private static IEnumerable<string> CandidateFolders(string root, bool allowNested)
    {
        if (File.Exists(Path.Combine(root, "SubModule.xml")))
        {
            yield return root;
            yield break;
        }
        IEnumerable<string> level1;
        try { level1 = Directory.EnumerateDirectories(root).ToList(); }
        catch { yield break; }
        foreach (var d1 in level1)
        {
            if (File.Exists(Path.Combine(d1, "SubModule.xml"))) { yield return d1; continue; }
            if (!allowNested) continue;
            IEnumerable<string> level2;
            try { level2 = Directory.EnumerateDirectories(d1).ToList(); }
            catch { continue; }
            foreach (var d2 in level2)
            {
                if (File.Exists(Path.Combine(d2, "SubModule.xml"))) yield return d2;
            }
        }
    }

    private static ModInfo? ReadModule(string folder)
    {
        try
        {
            var xmlPath = Path.Combine(folder, "SubModule.xml");
            var doc = new XmlDocument { XmlResolver = null };
            using (var reader = XmlReader.Create(xmlPath, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null }))
                doc.Load(reader);

            string Attr(string xpath)
            {
                var n = doc.SelectSingleNode(xpath);
                return n?.Attributes?["value"]?.Value?.Trim() ?? "";
            }

            var id = Attr("/Module/Id");
            if (string.IsNullOrEmpty(id)) return null;

            var info = new ModInfo
            {
                Id = id,
                Name = Attr("/Module/Name"),
                Version = Attr("/Module/Version"),
                Folder = folder,
            };
            if (string.IsNullOrEmpty(info.Name)) info.Name = id;

            foreach (XmlNode n in doc.SelectNodes("//DLLName") ?? doc.CreateElement("x").ChildNodes)
                AddListed(info, n.Attributes?["value"]?.Value);
            foreach (XmlNode n in doc.SelectNodes("//Assemblies/Assembly") ?? doc.CreateElement("x").ChildNodes)
                AddListed(info, n.Attributes?["value"]?.Value);

            var binRoot = Path.Combine(folder, "bin");
            bool carriesModReadyDll = false;
            if (Directory.Exists(binRoot))
            {
                var dirs = new List<string> { binRoot };
                try { dirs.AddRange(Directory.EnumerateDirectories(binRoot)); } catch { }
                // Win64 first so its copy is the one reported.
                dirs = dirs.OrderBy(d => d.IndexOf("Win64", StringComparison.OrdinalIgnoreCase) >= 0 ? 0 : 1).ToList();
                var wanted = new HashSet<string>(Libs.SelectMany(l => l.Dlls), StringComparer.OrdinalIgnoreCase);
                foreach (var dir in dirs)
                {
                    IEnumerable<string> files;
                    try { files = Directory.EnumerateFiles(dir, "*.dll").ToList(); }
                    catch { continue; }
                    foreach (var f in files)
                    {
                        var fn = Path.GetFileName(f);
                        if (fn.StartsWith("ModReady.", StringComparison.OrdinalIgnoreCase))
                            carriesModReadyDll = true;
                        if (wanted.Contains(fn) && !info.Dlls.ContainsKey(fn))
                            info.Dlls[fn] = new FoundDll { Path = f, Version = FileVersionOf(f) };
                    }
                }
            }
            // ModReady-built = one of ModReady's own module ids that carries ModReady.*.dll.
            // A third-party mod that merely bundles a ModReady DLL is not ModReady's.
            if (IncompatibleModDetector.IsModReadyOwnedId(info.Id) && carriesModReadyDll) info.IsModReadyBuilt = true;
            else if (string.Equals(info.Id, "ModReady", StringComparison.OrdinalIgnoreCase)) info.IsModReadyBuilt = true;
            return info;
        }
        catch
        {
            return null;
        }
    }

    private static void AddListed(ModInfo info, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        try { info.Listed.Add(Path.GetFileName(value!.Trim())); } catch { }
    }

    private static string FileVersionOf(string path)
    {
        try { return FileVersionInfo.GetVersionInfo(path).FileVersion ?? ""; }
        catch { return ""; }
    }

    // ------------------------------------------------------------------
    // Where to look
    // ------------------------------------------------------------------

    public static List<string> ResolveRoots()
    {
        var roots = new List<string>();
        void Add(string? p)
        {
            try
            {
                if (string.IsNullOrEmpty(p)) return;
                var full = Path.GetFullPath(p!).TrimEnd('\\', '/');
                if (Directory.Exists(full) && !roots.Contains(full, StringComparer.OrdinalIgnoreCase)) roots.Add(full);
            }
            catch { }
        }

        string? modulesRoot = null;
        string own = "";
        try { own = typeof(DuplicateLibraryDetector).Assembly.Location ?? ""; } catch { }

        // Own location: ...\Modules\<Id>\bin\... or ...\workshop\content\261550\<item>\bin\...
        try
        {
            var dir = string.IsNullOrEmpty(own) ? null : Path.GetDirectoryName(own);
            while (!string.IsNullOrEmpty(dir))
            {
                var name = Path.GetFileName(dir);
                if (string.Equals(name, "Modules", StringComparison.OrdinalIgnoreCase)) { modulesRoot = dir; break; }
                var parent = Path.GetDirectoryName(dir);
                if (!string.IsNullOrEmpty(parent)
                    && string.Equals(Path.GetFileName(parent), "261550", StringComparison.OrdinalIgnoreCase)
                    && dir!.IndexOf("workshop", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Add(parent); // workshop\content\261550
                    break;
                }
                dir = parent;
            }
        }
        catch { }

        // Game folder from the running exe: <game>\bin\Win64_Shipping_Client\
        if (modulesRoot == null)
        {
            try
            {
                var baseDir = AppDomain.CurrentDomain.BaseDirectory;
                var game = Path.GetFullPath(Path.Combine(baseDir, "..", ".."));
                var m = Path.Combine(game, "Modules");
                if (Directory.Exists(m)) modulesRoot = m;
            }
            catch { }
        }

        Add(modulesRoot);
        if (modulesRoot != null)
        {
            // <steamapps>\common\<game>\Modules -> <steamapps>\workshop\content\261550
            Add(Path.Combine(modulesRoot, "..", "..", "..", "workshop", "content", "261550"));
        }
        return roots;
    }

    // ------------------------------------------------------------------
    // Reporting
    // ------------------------------------------------------------------

    private static void WriteReport(List<DuplicateLibraryFinding> all)
    {
        try
        {
            var dir = Path.GetDirectoryName(RuntimeLog.Path);
            if (string.IsNullOrEmpty(dir)) return;
            var path = Path.Combine(dir!, ReportFile);
            if (all.Count == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            var sb = new StringBuilder();
            sb.AppendLine("==== ModReady duplicate-library report  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ====");
            sb.AppendLine("Two copies of Harmony, UIExtenderEx, ButterLib or MCM in one game can cause crashes");
            sb.AppendLine("and settings that do not save. ACTIVE rows are worth fixing. NOTE rows are usually harmless.");
            sb.AppendLine();
            int i = 1;
            foreach (var f in all.OrderByDescending(x => x.IsActive))
            {
                sb.AppendLine(i++ + ". [" + (f.IsActive ? "ACTIVE" : "NOTE") + "] " + f.Library);
                sb.AppendLine("     found: " + f.Summary);
                sb.AppendLine("     fix:   " + f.Action);
                sb.AppendLine();
            }
            File.WriteAllText(path, sb.ToString());
        }
        catch (Exception ex)
        {
            try { DiagLog.LogCaught(Tag, "WriteReport", ex); } catch { }
        }
    }

    /// <summary>Text for the in-game pop-up. Empty when nothing is active.</summary>
    public static string BuildPopupText(IReadOnlyList<DuplicateLibraryFinding> active)
    {
        if (active.Count == 0) return "";
        var sb = new StringBuilder();
        sb.Append("ModReady found ").Append(active.Count == 1 ? "a second copy" : active.Count + " second copies")
          .Append(" of a shared library. Two copies in one game can cause crashes and settings that do not save.\n\n");
        int shown = 0;
        foreach (var f in active)
        {
            if (shown == 4) break;
            sb.Append("* ").Append(string.IsNullOrEmpty(f.Short) ? f.Summary : f.Short)
              .Append("\n  What to do: ").Append(string.IsNullOrEmpty(f.ShortAction) ? f.Action : f.ShortAction).Append("\n\n");
            shown++;
        }
        if (active.Count > shown) sb.Append("And ").Append(active.Count - shown).Append(" more.\n\n");
        string logDir = "";
        try { logDir = Path.GetDirectoryName(RuntimeLog.Path) ?? ""; } catch { }
        sb.Append("Full list: the file ").Append(ReportFile).Append(" next to runtime.log")
          .Append(logDir.Length > 0 ? " (folder " + logDir + ")." : ".");
        return sb.ToString();
    }

    /// <summary>Stable signature of the active list, so the pop-up can be hidden until the list changes.</summary>
    public static string Signature(IReadOnlyList<DuplicateLibraryFinding> active)
    {
        unchecked
        {
            uint h = 2166136261;
            foreach (var s in active.Select(f => f.Library + "|" + f.Folder + "|" + f.DllName).OrderBy(x => x, StringComparer.Ordinal))
                foreach (var c in s + "\n") { h ^= c; h *= 16777619; }
            return h.ToString("x8");
        }
    }

    private static string? AckPath()
    {
        try
        {
            var lad = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(lad)) return null;
            var dir = Path.Combine(lad, "ModReady");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, AckFile);
        }
        catch { return null; }
    }

    public static bool IsAcknowledged(string signature)
    {
        try
        {
            var p = AckPath();
            return p != null && File.Exists(p) && string.Equals(File.ReadAllText(p).Trim(), signature, StringComparison.Ordinal);
        }
        catch { return false; }
    }

    public static void Acknowledge(string signature)
    {
        try { var p = AckPath(); if (p != null) File.WriteAllText(p, signature); } catch { }
    }

    // ------------------------------------------------------------------
    // Self-check on throw-away fixture folders. Used by the PowerShell test
    // (tests\Test-DuplicateLibraryDetector.ps1) and by the in-game self-test.
    // ------------------------------------------------------------------

    public static int RunFixtureSelfCheck(out int pass, out int fail, List<string> lines)
    {
        int p = 0, f = 0;
        void Check(string name, bool ok, string detail = "")
        {
            if (ok) p++; else f++;
            lines.Add((ok ? "PASS " : "FAIL ") + name + (ok || detail == "" ? "" : " -- " + detail));
        }

        var tmp = Path.Combine(Path.GetTempPath(), "modready-dupcheck-" + Guid.NewGuid().ToString("N"));
        try
        {
            string Mk(string root, string folder, string id, string ver, string[] dlls, string[]? listed = null, string? name = null)
            {
                var dir = Path.Combine(tmp, root, folder);
                Directory.CreateDirectory(Path.Combine(dir, "bin", "Win64_Shipping_Client"));
                var sb = new StringBuilder("<Module><Id value=\"" + id + "\" /><Name value=\"" + (name ?? id) + "\" /><Version value=\"" + ver + "\" /><SubModules>");
                foreach (var l in listed ?? new string[0])
                    sb.Append("<SubModule><Name value=\"x\" /><DLLName value=\"" + l + "\" /><Assemblies><Assembly value=\"" + l + "\" /></Assemblies></SubModule>");
                sb.Append("</SubModules></Module>");
                File.WriteAllText(Path.Combine(dir, "SubModule.xml"), sb.ToString());
                foreach (var d in dlls) File.WriteAllText(Path.Combine(dir, "bin", "Win64_Shipping_Client", d), "x");
                return dir;
            }
            string[] ownFoundation = { "ModReady.Foundation.dll" };
            void OwnFour(string root)
            {
                Mk(root, "Bannerlord.Harmony", "Bannerlord.Harmony", "v2.4.99.0", new[] { "Bannerlord.Harmony.dll", "0Harmony.dll", "ModReady.Foundation.dll" });
                Mk(root, "Bannerlord.UIExtenderEx", "Bannerlord.UIExtenderEx", "v3.0.99.0", new[] { "Bannerlord.UIExtenderEx.dll", "ModReady.Foundation.dll" });
                Mk(root, "Bannerlord.ButterLib", "Bannerlord.ButterLib", "v2.12.99.0", new[] { "Bannerlord.ButterLib.dll", "ModReady.Foundation.dll" });
                Mk(root, "Bannerlord.MBOptionScreen", "Bannerlord.MBOptionScreen", "v5.13.99.0", new[] { "MCMv5.dll", "0Harmony.dll", "ModReady.Foundation.dll" });
                Mk(root, "ModReady", "ModReady", "v1.2.2", ownFoundation);
            }
            void OfficialFour(string root)
            {
                Mk(root, "Bannerlord.Harmony", "Bannerlord.Harmony", "v2.4.2", new[] { "Bannerlord.Harmony.dll", "0Harmony.dll" });
                Mk(root, "Bannerlord.UIExtenderEx", "Bannerlord.UIExtenderEx", "v3.0.3", new[] { "Bannerlord.UIExtenderEx.dll" });
                Mk(root, "Bannerlord.ButterLib", "Bannerlord.ButterLib", "v2.12.0", new[] { "Bannerlord.ButterLib.dll" });
                Mk(root, "Bannerlord.MBOptionScreen", "Bannerlord.MBOptionScreen", "v5.13.1", new[] { "MCMv5.dll" });
            }

            // 1. ModReady alone: no false positive.
            OwnFour("c1");
            var r1 = Scan(new[] { Path.Combine(tmp, "c1") }, null);
            Check("ModReady's own four modules alone: no finding", r1.Count == 0, r1.Count + " finding(s)");

            // 2. Official BUTR only (ModReady absent): no finding.
            OfficialFour("c2");
            var r2 = Scan(new[] { Path.Combine(tmp, "c2") }, null);
            Check("official BUTR copy only: no finding", r2.Count == 0, r2.Count + " finding(s)");

            // 3. Harmony twice (ModReady in Modules, official in a Workshop item).
            OwnFour("c3\\Modules");
            Mk("c3/workshop/content/261550", "2859188632", "Bannerlord.Harmony", "v2.4.2", new[] { "Bannerlord.Harmony.dll", "0Harmony.dll" });
            var r3 = Scan(new[] { Path.Combine(tmp, "c3", "Modules"), Path.Combine(tmp, "c3", "workshop", "content", "261550") }, null);
            var d3 = r3.Where(x => x.IsActive).ToList();
            Check("Harmony twice: exactly one active finding", d3.Count == 1, d3.Count + " active");
            Check("Harmony twice: names Harmony and keeps the ModReady copy",
                  d3.Count == 1 && d3[0].Library == "Harmony" && d3[0].KeepFolder.EndsWith("Bannerlord.Harmony") && d3[0].Folder.Contains("2859188632"));
            Check("Harmony twice: action says what to remove", d3.Count == 1 && d3[0].Action.Contains("2859188632") && d3[0].Action.Contains("Turn off"));

            // 4. Two ModReady copies of UIExtenderEx.
            OwnFour("c4\\Modules");
            Mk("c4/workshop/content/261550", "111", "Bannerlord.UIExtenderEx", "v3.0.99.0", new[] { "Bannerlord.UIExtenderEx.dll", "ModReady.Foundation.dll" });
            var r4 = Scan(new[] { Path.Combine(tmp, "c4", "Modules"), Path.Combine(tmp, "c4", "workshop", "content", "261550") }, null);
            Check("two ModReady copies of UIExtenderEx: one finding", r4.Count(x => x.IsActive && x.Library == "UIExtenderEx") == 1);

            // 5. ButterLib and MCM duplicates at once.
            OwnFour("c5\\Modules");
            Mk("c5/workshop/content/261550", "1","Bannerlord.ButterLib", "v2.10.0", new[] { "Bannerlord.ButterLib.dll" });
            Mk("c5/workshop/content/261550", "2","Bannerlord.MBOptionScreen", "v5.10.0", new[] { "MCMv5.dll" });
            var r5 = Scan(new[] { Path.Combine(tmp, "c5", "Modules"), Path.Combine(tmp, "c5", "workshop", "content", "261550") }, null);
            Check("ButterLib and MCM duplicates: both named",
                  r5.Count(x => x.IsActive) == 2 && r5.Any(x => x.Library == "ButterLib") && r5.Any(x => x.Library == "MCM"));

            // 6. Third-party mod bundling an unlisted DLL: note only.
            var enabledOwn = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "Bannerlord.Harmony", "Bannerlord.UIExtenderEx", "Bannerlord.ButterLib", "Bannerlord.MBOptionScreen", "ModReady" };
            HashSet<string> With(params string[] extra) { var h = new HashSet<string>(enabledOwn, StringComparer.OrdinalIgnoreCase); foreach (var e in extra) h.Add(e); return h; }

            OwnFour("c6");
            Mk("c6", "SomeMod", "SomeMod", "v1.0.0", new[] { "MCMv5.dll", "SomeMod.dll" }, new[] { "SomeMod.dll" }, "Some Mod");
            var r6 = Scan(new[] { Path.Combine(tmp, "c6") }, With("SomeMod"));
            Check("bundled unlisted DLL: note only, not active", r6.Count == 1 && !r6[0].IsActive && r6[0].ModuleId == "SomeMod");

            // 7. Third-party mod that lists its own Harmony: active, names the mod.
            OwnFour("c7");
            Mk("c7", "LoudMod", "LoudMod", "v1.0.0", new[] { "0Harmony.dll", "LoudMod.dll" }, new[] { "LoudMod.dll", "0Harmony.dll" }, "Loud Mod");
            var r7 = Scan(new[] { Path.Combine(tmp, "c7") }, With("LoudMod"));
            var d7 = r7.Where(x => x.IsActive).ToList();
            Check("mod listing its own Harmony: active and named",
                  d7.Count == 1 && d7[0].ModuleName == "Loud Mod" && d7[0].Action.Contains("Turn off \"Loud Mod\""));

            // 8. Disabled mod: ignored.
            var r8 = Scan(new[] { Path.Combine(tmp, "c7") }, enabledOwn);
            Check("disabled mod with its own Harmony: ignored", r8.Count == 0, r8.Count + " finding(s)");

            // 8b. No library module installed: a mod's own copy is the only copy.
            Mk("c8b", "LoudMod", "LoudMod", "v1.0.0", new[] { "0Harmony.dll", "LoudMod.dll" }, new[] { "LoudMod.dll", "0Harmony.dll" }, "Loud Mod");
            var r8b = Scan(new[] { Path.Combine(tmp, "c8b") }, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "LoudMod" });
            Check("no library module installed: mod's own copy is not a duplicate", r8b.Count == 0, r8b.Count + " finding(s)");

            // 8c. Enabled list unknown: only the same-id check runs.
            var r8c = Scan(new[] { Path.Combine(tmp, "c7") }, null);
            Check("enabled list unknown: no guess about other mods", r8c.Count == 0, r8c.Count + " finding(s)");
            var r8d = Scan(new[] { Path.Combine(tmp, "c3", "Modules"), Path.Combine(tmp, "c3", "workshop", "content", "261550") }, null);
            Check("enabled list unknown: same module id twice still reported", r8d.Count(x => x.IsActive) == 1);

            // 8e. A third-party mod that bundles a ModReady DLL is not treated as ModReady's own.
            OwnFour("c8e");
            Mk("c8e", "Sneaky", "Sneaky", "v1.0.0", new[] { "ModReady.Foundation.dll", "0Harmony.dll", "Sneaky.dll" }, new[] { "Sneaky.dll", "0Harmony.dll" }, "Sneaky");
            var r8e = Scan(new[] { Path.Combine(tmp, "c8e") }, With("Sneaky"));
            Check("mod bundling a ModReady DLL is still checked", r8e.Count(x => x.IsActive && x.ModuleId == "Sneaky") == 1);

            // 8f. A leftover backup folder two levels under Modules is not a loaded module.
            OwnFour("c8f/Modules");
            Mk("c8f/Modules/_old", "Bannerlord.Harmony", "Bannerlord.Harmony", "v2.4.2", new[] { "Bannerlord.Harmony.dll", "0Harmony.dll" });
            var r8f = Scan(new[] { Path.Combine(tmp, "c8f", "Modules") }, null);
            Check("nested backup folder under Modules is ignored", r8f.Count == 0, r8f.Count + " finding(s)");

            // 8h. A game folder that merely has "Workshop" in its name does not switch on nested scanning.
            OwnFour("c8h/Workshop Games/Modules");
            Mk("c8h/Workshop Games/Modules/_old", "Bannerlord.Harmony", "Bannerlord.Harmony", "v2.4.2", new[] { "Bannerlord.Harmony.dll", "0Harmony.dll" });
            var r8h = Scan(new[] { Path.Combine(tmp, "c8h", "Workshop Games", "Modules") }, null);
            Check("path containing the word Workshop: nested backup still ignored", r8h.Count == 0, r8h.Count + " finding(s)");

            // 8g. A junction to an already-scanned folder is the same install.
            try
            {
                OwnFour("c8g/Modules");
                Directory.CreateDirectory(Path.Combine(tmp, "c8g", "workshop", "content", "261550"));
                var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe",
                    "/c mklink /J \"" + Path.Combine(tmp, "c8g", "workshop", "content", "261550", "999") + "\" \"" + Path.Combine(tmp, "c8g", "Modules", "Bannerlord.Harmony") + "\"")
                { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
                using (var pr = System.Diagnostics.Process.Start(psi)) { pr!.WaitForExit(10000); }
                if (Directory.Exists(Path.Combine(tmp, "c8g", "workshop", "content", "261550", "999")))
                {
                    var r8g = Scan(new[] { Path.Combine(tmp, "c8g", "Modules"), Path.Combine(tmp, "c8g", "workshop", "content", "261550") }, null);
                    Check("junction to the same folder is not a second copy", r8g.Count == 0, r8g.Count + " finding(s)");
                }
                else lines.Add("SKIP junction test (mklink not available)");
            }
            catch (Exception jx) { lines.Add("SKIP junction test (" + jx.GetType().Name + ")"); }

            // 9. Broken SubModule.xml does not crash and does not flag.
            OwnFour("c9");
            var broken = Path.Combine(tmp, "c9", "Broken");
            Directory.CreateDirectory(broken);
            File.WriteAllText(Path.Combine(broken, "SubModule.xml"), "<Module><Id value=");
            var r9 = Scan(new[] { Path.Combine(tmp, "c9") }, null);
            Check("broken SubModule.xml: no crash, no finding", r9.Count == 0);

            // 10. Missing root: no crash.
            var r10 = Scan(new[] { Path.Combine(tmp, "does-not-exist") }, null);
            Check("missing root: no crash, no finding", r10.Count == 0);

            // 11. Same copy reached through two roots is not a duplicate.
            var r11 = Scan(new[] { Path.Combine(tmp, "c1"), Path.Combine(tmp, "c1") }, null);
            Check("same folder listed twice is not a duplicate", r11.Count == 0);

            // 12. Pop-up text and signature.
            var txt = BuildPopupText(d3);
            Check("pop-up text names the library and a fix", txt.Contains("Harmony") && txt.Contains("What to do"));
            Check("pop-up text has no doubled word (folder folder / item item)",
                  txt.IndexOf("folder folder", StringComparison.OrdinalIgnoreCase) < 0 && txt.IndexOf("item item", StringComparison.OrdinalIgnoreCase) < 0, txt);
            OwnFour("c8i/Modules");
            Mk("c8i/Modules", "ZZ_DupHarmony", "Bannerlord.Harmony", "v2.4.2", new[] { "Bannerlord.Harmony.dll", "0Harmony.dll" });
            var dupFolder = Scan(new[] { Path.Combine(tmp, "c8i", "Modules") }, null);
            var dupTxt = BuildPopupText(dupFolder.Where(x => x.IsActive).ToList());
            Check("extra copy in Modules: text reads 'Delete the extra folder ZZ_DupHarmony from Modules'",
                  dupTxt.Contains("Delete the extra folder ZZ_DupHarmony from Modules") && dupTxt.IndexOf("folder folder", StringComparison.OrdinalIgnoreCase) < 0, dupTxt);
            Check("pop-up text uses short names, not full paths",!txt.Contains(Path.GetTempPath()) && txt.Contains("Steam Workshop item 2859188632"), txt);
            Check("pop-up text empty when nothing active", BuildPopupText(new List<DuplicateLibraryFinding>()) == "");
            Check("signature is stable", Signature(d3) == Signature(d3) && Signature(d3) != Signature(d7));
        }
        catch (Exception ex)
        {
            f++;
            lines.Add("FAIL self-check threw " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        }
        pass = p;
        fail = f;
        return p + f;
    }
}

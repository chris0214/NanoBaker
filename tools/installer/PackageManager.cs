// Copyright 2026 克里斯提亚娜/椰果柠檬冰茶. Standalone Windows installer, no Unity dependencies.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Web.Script.Serialization;

static class PackageManager
{
    const string Id = "io.github.z3y.glim";
    static Dictionary<string,object> Read(string path)
    {
        return new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(File.ReadAllText(path));
    }

    static void Plain(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("此路径是链接，请先核对实际目录。\n" + path);
    }

    static string DirectoryIn(string root, string child)
    {
        string path = Path.GetFullPath(Path.Combine(root,child));
        if (!path.StartsWith(root.TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase))
            throw new IOException("目录越界");
        Directory.CreateDirectory(path);
        Plain(path);
        return path;
    }

    static string VersionOf(string folder)
    {
        Plain(folder);
        string path = Path.Combine(folder, "package.json");
        Plain(path);
        var info = Read(path);
        if ((string)info["name"] != Id) throw new IOException("已有同名文件夹不属于 Glim，已保留。");
        return (string)info["version"];
    }

    static IEnumerable<string> Files(string folder)
    {
        Plain(folder);
        foreach (string file in Directory.EnumerateFiles(folder)) { Plain(file); yield return file; }
        foreach (string dir in Directory.EnumerateDirectories(folder))
            foreach (string file in Files(dir)) yield return file;
    }

    static void ValidateProject(string root, string packages)
    {
        Plain(root);
        Plain(packages);
        Plain(Path.Combine(packages,"manifest.json"));
        if (!File.Exists(Path.Combine(root,@"ProjectSettings\ProjectVersion.txt")) ||
            !Directory.Exists(Path.Combine(root,"Assets"))) throw new IOException("请选择含 Assets、Packages 和 ProjectSettings 的 Unity 工程根目录。");
        var manifest = Read(Path.Combine(packages,"manifest.json"));
        if (((Dictionary<string,object>)manifest["dependencies"]).ContainsKey(Id))
            throw new IOException("此工程已在清单中指定 Glim 或 NanoBaker。请先用原包管理器处理该依赖，以免出现两套脚本。");
        foreach (var dir in Directory.EnumerateDirectories(packages))
        {
            if (string.Equals(Path.GetFileName(dir), Id, StringComparison.OrdinalIgnoreCase)) continue;
            string path=Path.Combine(dir,"package.json");
            if (File.Exists(path) && (string)Read(path)["name"] == Id)
                throw new IOException("发现另一份 Glim，已停止。\n"+dir);
        }
    }

    static void CheckLooseScripts(string dir)
    {
        // Do not recurse into junctions or follow a cycle in a linked asset store.
        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
        if (File.Exists(Path.Combine(dir,"GlimLightmapper.cs")))
            throw new IOException("Assets 下已有 Glim 脚本，请先备份并移出旧副本。\n"+dir);
        foreach (string child in Directory.EnumerateDirectories(dir)) CheckLooseScripts(child);
    }

    static void Extract(string dest)
    {
        using (var data = Assembly.GetExecutingAssembly().GetManifestResourceStream("glim.zip"))
        using (var sha = SHA256.Create())
        {
            if (BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "") != Release.Hash)
                throw new IOException("内置包校验失败，请重新获取安装程序。");
            data.Position = 0;
            using (var zip = new ZipArchive(data,ZipArchiveMode.Read))
            foreach (var entry in zip.Entries)
            {
                if (!entry.FullName.StartsWith(Id+"/", StringComparison.Ordinal)) throw new IOException("包路径不匹配");
                string name=entry.FullName.Substring(Id.Length+1);
                if (name.Contains(":") || name.Contains("\\") || name.Split('/').Any(s=>s==""||s=="."||s==".."))
                    throw new IOException("无效的包路径");
                string target=Path.Combine(dest,name);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                entry.ExtractToFile(target);
            }
        }
        if (VersionOf(dest)!=Release.Version) throw new IOException("包版本不匹配");
    }

    static void RequireClosed(string path)
    {
        if (!File.Exists(path)) return;
        // A failed Unity import can leave a stale lock. Never delete it or bypass a running editor.
        if (System.Diagnostics.Process.GetProcessesByName("Unity").Length==0)
        {
            try { using(File.Open(path,FileMode.Open,FileAccess.Read,FileShare.None)) return; }
            catch (IOException) { }
        }
        throw new IOException("工程仍有 Unity 锁。请先关闭编辑器，再重试。");
    }

    // A sibling move switches the whole embedded package. Never merge files into a live copy.
    internal static string Apply(string project, string action)
    {
        if (action!="install" && action!="uninstall" && action!="restore") throw new ArgumentException("未知操作");
        project=project.Trim().Trim('"');
        if (String.IsNullOrWhiteSpace(project) || !Path.IsPathRooted(project))
            throw new IOException("请选择完整的工程路径。");
        string root=Path.GetFullPath(project);
        if (root==Path.GetPathRoot(root)) throw new IOException("请选择工程目录。");
        root=root.TrimEnd('\\');
        string packages=Path.Combine(root,"Packages");
        ValidateProject(root,packages);
        string unityLock=Path.Combine(root,@"Temp\UnityLockfile");
        RequireClosed(unityLock);
        if (action!="uninstall") CheckLooseScripts(Path.Combine(root,"Assets"));
        string home=DirectoryIn(DirectoryIn(root,"GlimBackups"),"Packages");
        using (File.Open(Path.Combine(home,"manager.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None))
        {
            string live=Path.Combine(packages,Id);
            bool exists=Directory.Exists(live);
            string prior=exists?VersionOf(live):"";
            if (exists) foreach (var f in Files(live)) { } // reject redirects before moving anything
            if (action=="uninstall" && !exists) return "工程中没有嵌入安装的 NanoBaker 或 Glim。";
            string source=null;
            if (action=="restore")
            {
                source=Directory.EnumerateDirectories(home,"backup-*").OrderByDescending(s=>s,StringComparer.Ordinal)
                    .FirstOrDefault(s=>Directory.Exists(Path.Combine(s,Id)));
                if (source==null) throw new IOException("此工程里没有可恢复的安装备份。");
                Plain(source);
                source=Path.Combine(source,Id);
                VersionOf(source);
            }
            string tag=DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff")+"-"+Guid.NewGuid().ToString("N");
            string stage=null, version=null;
            if (action!="uninstall")
            {
                stage=DirectoryIn(home,"stage-"+tag);
                if(source==null) Extract(stage);
                else foreach(string f in Files(source))
                {
                    string target=Path.Combine(stage,f.Substring(source.Length+1));
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    File.Copy(f,target);
                }
                version=VersionOf(stage);
            }
            string backup=exists?Path.Combine(DirectoryIn(home,"backup-"+tag),Id):null;
            RequireClosed(unityLock);
            if (exists) Directory.Move(live,backup);
            try { if (stage!=null) Directory.Move(stage,live); }
            catch
            {
                if (exists && !Directory.Exists(live)) Directory.Move(backup,live);
                throw;
            }
            string message=action=="uninstall" ? "已卸载插件，已保留场景、设置和烘焙文件。" : (action=="restore"?"已恢复插件 ":"已安装 NanoBaker ")+version+"。现在可以打开工程。";
            if (exists) message+="\n\n原版本 "+prior+" 保存在\n"+backup;
            return message;
        }
    }
}

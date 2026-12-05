using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;

static class Installer
{
    const string Product = "Сопроводительное для HeadHunter";
    const string Executable = "HHCoverLetter.exe";

    [STAThread] static void Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == "--verify") { Verify(); return; }
            if (!Ask("Установить приложение для текущего пользователя?")) return;
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HHCoverLetter");
            var target = Path.Combine(root, "App");
            var running = Process.GetProcessesByName("HHCoverLetter");
            try { if (running.Length != 0) throw new InvalidOperationException("Закройте приложение перед обновлением."); }
            finally { foreach (var process in running) process.Dispose(); }

            InstallFiles(root, target);
            CreateShortcut(Path.Combine(target, Executable));

            var node = Dependencies.NodeVersion(Dependencies.FindNode());
            if ((node == null || node.Major < 24) && Ask("Node.js 24 или новее не найден в стандартном расположении. Установить Node.js LTS через WinGet?"))
                InstallDependency("OpenJS.NodeJS.LTS", "Node.js");
            if (Dependencies.FindOllama("ollama.exe") == null && Ask("Ollama не найдена. Установить Ollama через WinGet?"))
                InstallDependency("Ollama.Ollama", "Ollama");

            var sourceSnapshot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "resume.local.json"));
            var localData = Path.Combine(root, "Data");
            var destinationSnapshot = Path.Combine(localData, "resume.local.json");
            if (File.Exists(sourceSnapshot) && !File.Exists(destinationSnapshot) &&
                Ask("Рядом с установщиком найден локальный снимок резюме. Использовать его в приложении?"))
            {
                Directory.CreateDirectory(localData);
                File.Copy(sourceSnapshot, destinationSnapshot);
            }

            if (Ask("Приложение установлено. Открыть его?\n\nЕсли модели ещё нет, выберите «Скачать модель» в настройках Ollama."))
                Process.Start(new ProcessStartInfo(Path.Combine(target, Executable)) { UseShellExecute = true, WorkingDirectory = target });
        }
        catch (Exception error)
        {
            if (args.Length == 1 && args[0] == "--verify") { Environment.ExitCode = 1; return; }
            MessageBox.Show(error.Message, Product, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    static bool Ask(string message)
    {
        return MessageBox.Show(message, Product, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
    }

    static ZipArchive Payload()
    {
        return new ZipArchive(Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"), ZipArchiveMode.Read);
    }

    static void Verify()
    {
        using (var archive = Payload())
        {
            foreach (var name in new[] { Executable, "server.mjs", "batch.mjs", "extension/manifest.json" })
                if (Find(archive, name) == null) throw new InvalidDataException("Missing package file: " + name);
            if (archive.Entries.Any(entry => entry.Name.IndexOf("resume.local", StringComparison.OrdinalIgnoreCase) >= 0))
                throw new InvalidDataException("Personal snapshot included in installer.");
            foreach (var entry in archive.Entries)
                using (var stream = entry.Open()) stream.CopyTo(Stream.Null);
        }
    }

    static ZipArchiveEntry Find(ZipArchive archive, string name)
    {
        return archive.Entries.FirstOrDefault(entry => entry.FullName.Replace('\\', '/') == name);
    }

    static void InstallFiles(string root, string target)
    {
        Verify();
        Directory.CreateDirectory(root);
        var stage = Path.Combine(root, "stage-" + Guid.NewGuid().ToString("N"));
        var backup = Path.Combine(root, "backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            using (var archive = Payload()) archive.ExtractToDirectory(stage);
            if (Directory.Exists(target)) Directory.Move(target, backup);
            try { Directory.Move(stage, target); }
            catch { if (Directory.Exists(backup)) Directory.Move(backup, target); throw; }
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
    }

    static void CreateShortcut(string target)
    {
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        Directory.CreateDirectory(programs);
        var type = Type.GetTypeFromProgID("WScript.Shell");
        dynamic shell = Activator.CreateInstance(type);
        dynamic link = shell.CreateShortcut(Path.Combine(programs, "HH Cover Letter.lnk"));
        link.TargetPath = target;
        link.WorkingDirectory = Path.GetDirectoryName(target);
        link.Save();
    }

    static void InstallDependency(string id, string title)
    {
        try
        {
            var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
            var info = new ProcessStartInfo(File.Exists(exe) ? exe : "winget.exe",
                "install --id " + id + " --exact --source winget --accept-source-agreements --accept-package-agreements")
                { UseShellExecute = true };
            using (var process = Process.Start(info))
            {
                process.WaitForExit();
                if (process.ExitCode != 0)
                    MessageBox.Show(title + ": WinGet завершился с кодом " + process.ExitCode + ". Вы можете установить компонент отдельно.", Product);
            }
        }
        catch (Exception error)
        {
            MessageBox.Show("Не удалось установить " + title + " через WinGet. " + error.Message, Product);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Win32;

sealed class Desktop
{
    readonly Window window;
    readonly JavaScriptSerializer json = new JavaScriptSerializer();
    readonly HttpClient http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(20) };
    readonly DispatcherTimer poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
    readonly string installation = AppDomain.CurrentDomain.BaseDirectory;
    readonly string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HHCoverLetter", "Data");
    Process server;
    bool polling;
    string lastBatch;
    string activeModel;
    string activeContact;
    string activeHhToken;
    bool closing;
    readonly Settings settings;

    sealed class Settings
    {
        public string Node { get; set; }
        public string Model { get; set; }
        public string Resume { get; set; }
        public string Contact { get; set; }
        public string ProtectedKey { get; set; }
        public string ProtectedToken { get; set; }
        public string Links { get; set; }
    }

    sealed class InboxItem { public string id { get; set; } public string url { get; set; } }
    sealed class BatchEnvelope
    {
        public Batch batch { get; set; }
        public InboxItem[] inbox { get; set; }
    }
    sealed class Batch { public string id { get; set; } public Job[] items { get; set; } }
    sealed class Job
    {
        public string url { get; set; }
        public string title { get; set; }
        public string pay { get; set; }
        public string state { get; set; }
        public string letter { get; set; }
        public string error { get; set; }
        public string Display
        {
            get {
                var label = state == "ready" ? "Готово" : state == "failed" ? "Ошибка" : state == "running" ? "В работе" : "В очереди";
                var salary = String.IsNullOrWhiteSpace(pay) ? (String.IsNullOrWhiteSpace(title) ? "" : " · Зарплата не указана") : " · " + pay;
                return label + "  |  " + (String.IsNullOrWhiteSpace(title) ? url : title) + salary;
            }
        }
    }

    [STAThread] static void Main(string[] args)
    {
        try
        {
            bool created;
            using (var singleton = new System.Threading.Mutex(true, @"Local\HHCoverLetterDesktop", out created))
            {
                if (!created) { MessageBox.Show("Приложение уже запущено."); return; }
                Application app = new Application();
                using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Window.xaml"))
                {
                    var view = (Window)XamlReader.Load(stream);
                    if (args.Length == 1 && args[0] == "--validate-ui")
                    {
                        foreach (var name in new[] { "Start", "NodePath", "OllamaState", "ResumeUrl", "Links", "Results", "Letter" })
                            if (view.FindName(name) == null) throw new InvalidDataException("Missing WPF control: " + name);
                        return;
                    }
                    app.Run(new Desktop(view).window);
                }
            }
        }
        catch (Exception error) { if (args.Length == 1 && args[0] == "--validate-ui") Environment.ExitCode = 1; else MessageBox.Show(error.Message, "Сопроводительное для HeadHunter"); }
    }

    Desktop(Window view)
    {
        window = view;
        Directory.CreateDirectory(data);
        settings = LoadSettings();
        Field("NodePath").Text = settings.Node ?? Dependencies.FindNode() ?? "";
        At<ComboBox>("Model").Text = settings.Model ?? "qwen3.5:4b";
        Field("ResumeUrl").Text = settings.Resume ?? "";
        var localSnapshot = Path.Combine(data, "resume.local.json");
        if (Field("ResumeUrl").Text.Length == 0 && File.Exists(localSnapshot))
        {
            try
            {
                var snapshot = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(localSnapshot));
                Field("ResumeUrl").Text = "https://" + snapshot["host"] + "/resume/" + snapshot["id"];
            }
            catch (Exception error) { AddLog("Не удалось прочитать локальный снимок: " + error.Message); }
        }
        Field("Contact").Text = settings.Contact ?? "";
        Field("Links").Text = settings.Links ?? "";
        At<PasswordBox>("HhToken").Password = Unprotect(settings.ProtectedToken);
        var key = Unprotect(settings.ProtectedKey);
        if (key.Length == 0) key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        At<PasswordBox>("LocalKey").Password = key;

        Wire("Start", StartServer);
        Wire("Stop", StopServer);
        Wire("NodeCheck", CheckNode);
        Wire("NodeBrowse", async () => {
            var picker = new OpenFileDialog { Filter = "Node.js|node.exe", CheckFileExists = true };
            if (picker.ShowDialog(window) == true) { Field("NodePath").Text = picker.FileName; SaveSettings(); await CheckNode(); }
        });
        Wire("OllamaCheck", CheckOllama);
        Wire("OllamaStart", StartOllama);
        Wire("OllamaPull", PullModel);
        Wire("ImportSnapshot", ImportResume);
        Wire("CheckResume", CheckResume);
        Wire("OpenExtension", () => Shell(Path.Combine(installation, "extension")));
        Wire("CopyResume", () => Copy(Field("ResumeUrl").Text));
        Wire("CopyKey", () => Copy(Key));
        Wire("BatchStart", Enqueue);
        Wire("OpenVacancy", OpenSelected);
        Wire("CopyLetter", () => Copy(Selected == null ? null : Selected.letter));
        At<ListBox>("Results").SelectionChanged += (sender, args) => ShowSelected();
        At<Button>("Stop").IsEnabled = false;
        window.Loaded += async (sender, args) => { await Report(CheckNode); await Report(CheckOllama); };
        poll.Tick += async (sender, args) => await RefreshResults();
        window.Closing += (sender, args) =>
        {
            if (IsRunning && MessageBox.Show(window, "Закрытие приложения остановит сервер и очередь. Закрыть окно?", "Сервер работает", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            { args.Cancel = true; return; }
            closing = true;
            poll.Stop();
            try { SaveSettings(); } catch (IOException error) { MessageBox.Show(window, error.Message); }
            if (IsRunning) server.Kill();
        };
    }

    T At<T>(string name) where T : class { return (T)window.FindName(name); }
    TextBox Field(string name) { return At<TextBox>(name); }
    void Text(string name, string value) { At<TextBlock>(name).Text = value; }
    string Key { get { return At<PasswordBox>("LocalKey").Password; } }
    string Model { get { return At<ComboBox>("Model").Text.Trim(); } }
    bool IsRunning { get { return server != null && !server.HasExited; } }
    Job Selected { get { return At<ListBox>("Results").SelectedItem as Job; } }

    void Wire(string name, Func<Task> operation)
    {
        At<Button>(name).Click += async (sender, args) => {
            var button = (Button)sender;
            button.IsEnabled = false;
            try { await Report(operation); }
            finally { button.IsEnabled = name != "Stop" || IsRunning; }
        };
    }

    async Task Report(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception error) { AddLog(error.Message); MessageBox.Show(window, error.Message, "Не удалось выполнить действие"); }
    }

    void AddLog(string message)
    {
        var field = Field("Log");
        if (field.Text.Length > 15000) field.Text = field.Text.Substring(field.Text.Length - 9000);
        field.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " + message + Environment.NewLine);
        field.ScrollToEnd();
    }

    async Task CheckNode()
    {
        var path = Field("NodePath").Text.Trim().Trim('"');
        var version = await Task.Run(() => Dependencies.NodeVersion(path));
        Text("NodeState", version == null ? "Node.js не найден" : "Node.js " + version + (version.Major < 24 ? " · требуется версия 24 или новее" : " · доступен"));
    }

    async Task<string[]> Models()
    {
        var raw = await http.GetStringAsync("http://127.0.0.1:11434/api/tags");
        var root = json.Deserialize<Dictionary<string, object>>(raw);
        return ((System.Collections.IEnumerable)root["models"]).Cast<Dictionary<string, object>>().Select(row => Convert.ToString(row["name"])).ToArray();
    }

    async Task CheckOllama()
    {
        try
        {
            var current = Model;
            At<ComboBox>("Model").ItemsSource = await Models();
            At<ComboBox>("Model").Text = current;
            Text("OllamaState", "Ollama доступна · модель " + (((string[])At<ComboBox>("Model").ItemsSource).Contains(current) ? "найдена" : "не загружена"));
        }
        catch (HttpRequestException) { Text("OllamaState", "Ollama не отвечает на порту 11434"); }
        catch (TaskCanceledException) { Text("OllamaState", "Истекло время ожидания Ollama"); }
    }

    async Task StartOllama()
    {
        try { await Models(); return; } catch (HttpRequestException) {}
        var app = Dependencies.FindOllama("ollama app.exe");
        if (app == null) throw new InvalidOperationException("Установите Ollama или запустите её из меню «Пуск».");
        Process.Start(new ProcessStartInfo(app) { UseShellExecute = true });
        await Task.Delay(1500);
        await CheckOllama();
    }

    async Task PullModel()
    {
        var cli = Dependencies.FindOllama("ollama.exe");
        var name = Model;
        if (cli == null) throw new InvalidOperationException("Не найден ollama.exe.");
        if (!Regex.IsMatch(name, @"^[a-zA-Z0-9][a-zA-Z0-9_./:-]{0,140}$")) throw new InvalidOperationException("Введите имя модели Ollama.");
        AddLog("Загрузка модели " + name + "…");
        using (var process = StartLogged(Dependencies.Hidden(cli, "pull " + name)))
        {
            await Task.Run(() => process.WaitForExit());
            if (process.ExitCode != 0) throw new InvalidOperationException("Ollama не смогла скачать модель. Подробности в журнале.");
        }
        await CheckOllama();
    }

    Process StartLogged(ProcessStartInfo info)
    {
        var process = new Process { StartInfo = info };
        DataReceivedEventHandler received = (sender, args) => {
            if (!String.IsNullOrWhiteSpace(args.Data) && !closing) window.Dispatcher.BeginInvoke(new Action(() => AddLog(args.Data)));
        };
        process.OutputDataReceived += received;
        process.ErrorDataReceived += received;
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    async Task StartServer()
    {
        if (IsRunning) return;
        var node = Field("NodePath").Text.Trim().Trim('"');
        var version = await Task.Run(() => Dependencies.NodeVersion(node));
        if (version == null || version.Major < 24) throw new InvalidOperationException("Выберите рабочий node.exe версии 24 или новее.");
        var model = Model;
        var models = await Models();
        if (!models.Contains(model)) throw new InvalidOperationException("Сначала скачайте выбранную модель Ollama.");
        var contact = Field("Contact").Text.Trim();
        if (contact.Length != 0 && !Regex.IsMatch(contact, @"^[^\s@]+@[^\s@]+\.[^\s@]+$"))
            throw new InvalidOperationException("Проверьте email для API HeadHunter.");
        var file = Path.Combine(installation, "server.mjs");
        var info = Dependencies.Hidden(node, "\"" + file + "\"");
        info.WorkingDirectory = installation;
        info.StandardOutputEncoding = Encoding.UTF8;
        info.StandardErrorEncoding = Encoding.UTF8;
        info.EnvironmentVariables["COVER_LETTER_TOKEN"] = Key;
        info.EnvironmentVariables["OLLAMA_MODEL"] = model;
        info.EnvironmentVariables["HH_CONTACT"] = contact.Length == 0 ? "desktop" : contact;
        info.EnvironmentVariables["HH_ACCESS_TOKEN"] = At<PasswordBox>("HhToken").Password.Trim();
        info.EnvironmentVariables["COVER_LETTER_RESUME_SNAPSHOT"] = Path.Combine(data, "resume.local.json");
        var started = StartLogged(info);
        server = started;
        Text("ServerState", "Запуск сервера…");
        try
        {
            for (int attempt = 0; attempt < 20 && !started.HasExited; attempt++)
            {
                try { await Api<object>("health", null); break; }
                catch (HttpRequestException) { if (attempt == 19) throw; }
                await Task.Delay(150);
            }
            if (started.HasExited) throw new InvalidOperationException("Сервер завершился. Проверьте журнал и порт 8932.");
        }
        catch
        {
            if (!started.HasExited) started.Kill();
            Text("ServerState", "Ошибка запуска");
            throw;
        }
        started.Exited += (sender, args) => window.Dispatcher.BeginInvoke(new Action(() => {
            if (server != started || closing) return;
            poll.Stop();
            Text("ServerState", "Сервер остановлен");
            At<Button>("Stop").IsEnabled = false;
        }));
        started.EnableRaisingEvents = true;
        activeContact = contact;
        activeModel = model;
        activeHhToken = info.EnvironmentVariables["HH_ACCESS_TOKEN"];
        Text("ServerState", "Сервер работает");
        At<Button>("Stop").IsEnabled = true;
        SaveSettings();
        poll.Start();
    }

    async Task StopServer()
    {
        if (!IsRunning) return;
        if (MessageBox.Show(window, "Остановить сервер и текущую очередь?", "Остановка сервера", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var process = server;
        process.Kill();
        await Task.Run(() => process.WaitForExit());
        poll.Stop();
        Text("ServerState", "Сервер остановлен");
    }

    async Task<T> Api<T>(string path, object body)
    {
        using (var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, "http://127.0.0.1:8932/" + path))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Key);
            if (body != null) request.Content = new StringContent(json.Serialize(body), Encoding.UTF8, "application/json");
            using (var response = await http.SendAsync(request))
            {
                var content = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                {
                    var result = json.Deserialize<Dictionary<string, string>>(content);
                    throw new HttpRequestException(result["error"]);
                }
                return json.Deserialize<T>(content);
            }
        }
    }

    Task ImportResume()
    {
        if (IsRunning) throw new InvalidOperationException("Остановите сервер перед импортом нового снимка.");
        var dialog = new OpenFileDialog { Filter = "Снимок резюме JSON|*.json", CheckFileExists = true };
        if (dialog.ShowDialog(window) != true) return Task.FromResult(0);
        var content = File.ReadAllText(dialog.FileName);
        var snapshot = json.Deserialize<Dictionary<string, object>>(content);
        if (!snapshot.ContainsKey("facts") || !snapshot.ContainsKey("host") || !snapshot.ContainsKey("id"))
            throw new InvalidOperationException("Файл не похож на локальный снимок HeadHunter.");
        var host = Convert.ToString(snapshot["host"]);
        var id = Convert.ToString(snapshot["id"]);
        if ((host != "hh.ru" && host != "headhunter.kg") || !Regex.IsMatch(id, "^[a-f0-9]{16,64}$"))
            throw new InvalidOperationException("В снимке нет корректной ссылки на резюме.");
        File.WriteAllText(Path.Combine(data, "resume.local.json"), content, new UTF8Encoding(false));
        Field("ResumeUrl").Text = "https://" + host + "/resume/" + id;
        Text("ResumeState", "Снимок загружен. Запустите сервер для проверки.");
        SaveSettings();
        return Task.FromResult(0);
    }

    async Task CheckResume()
    {
        RequireServer();
        var result = await Api<Dictionary<string, object>>("resume", new { resumeUrl = Field("ResumeUrl").Text.Trim() });
        object source;
        Text("ResumeState", result.TryGetValue("source", out source) && Convert.ToString(source) == "snapshot" ? "Загружен локальный снимок" : "Резюме загружено через HeadHunter");
        SaveSettings();
    }

    void RequireServer()
    {
        if (!IsRunning) throw new InvalidOperationException("Сначала запустите локальный сервер.");
        if (activeModel != Model || activeContact != Field("Contact").Text.Trim() || activeHhToken != At<PasswordBox>("HhToken").Password.Trim())
            throw new InvalidOperationException("Перезапустите сервер, чтобы применить изменённые настройки.");
    }

    async Task Enqueue()
    {
        RequireServer();
        var urls = Regex.Split(Field("Links").Text.Trim(), @"\s+").Where(value => value.Length > 0).ToArray();
        if (urls.Length == 0) throw new InvalidOperationException("Добавьте ссылки на вакансии.");
        var batch = await Api<Batch>("batches", new { urls, resumeUrl = Field("ResumeUrl").Text.Trim() });
        RenderResults(batch);
        SaveSettings();
    }

    async Task RefreshResults()
    {
        if (polling || !IsRunning) return;
        polling = true;
        try
        {
            var result = await Api<BatchEnvelope>("batches/latest", null);
            if (result.batch != null) RenderResults(result.batch);
            if (result.inbox != null && result.inbox.Length > 0) await ImportVacancies(result.inbox);
        }
        catch (Exception error) { Text("BatchState", error.Message); }
        finally { polling = false; }
    }

    static string VacancyKey(string url)
    {
        var match = Regex.Match(url, @"^https://(?:[a-z0-9-]+\.)*(hh\.ru|headhunter\.kg)/vacancy/([0-9]+)(?=[/?#]|$)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() + "/" + match.Groups[2].Value : url;
    }

    async Task ImportVacancies(InboxItem[] inbox)
    {
        var input = Field("Links");
        var known = new HashSet<string>(Regex.Split(input.Text, @"\s+").Where(value => value.Length > 0).Select(VacancyKey));
        var incoming = inbox.Where(item => known.Add(VacancyKey(item.url))).Select(item => item.url).ToArray();
        if (incoming.Length > 0)
        {
            var current = input.Text.TrimEnd();
            input.Text = (current.Length == 0 ? "" : current + Environment.NewLine) + String.Join(Environment.NewLine, incoming);
        }

        // Acknowledge only after persisting the list, so repeating delivery is safe.
        SaveSettings();
        await Api<object>("vacancy-inbox/ack", new { ids = inbox.Select(item => item.id).ToArray() });
        if (incoming.Length > 0)
        {
            AddLog("Добавлено из Firefox: " + incoming.Length);
            if (String.IsNullOrWhiteSpace(At<TextBlock>("BatchState").Text)) Text("BatchState", "В список добавлены вакансии из Firefox.");
        }
    }



    void RenderResults(Batch batch)
    {
        var serialized = json.Serialize(batch);
        if (serialized == lastBatch) return;
        lastBatch = serialized;
        var list = At<ListBox>("Results");
        var url = Selected == null ? "" : Selected.url;
        list.ItemsSource = batch.items;
        list.SelectedItem = batch.items.FirstOrDefault(job => job.url == url) ?? batch.items.FirstOrDefault();
        var ready = batch.items.Count(job => job.state == "ready");
        var failed = batch.items.Count(job => job.state == "failed");
        Text("BatchState", "Готово " + ready + " из " + batch.items.Length + (failed == 0 ? "" : " · Ошибок: " + failed));
    }

    void ShowSelected()
    {
        var job = Selected;
        Field("Letter").Text = job == null ? "" : job.url + Environment.NewLine + Environment.NewLine + (job.letter ?? job.error ?? "");
        At<Button>("CopyLetter").IsEnabled = job != null && !String.IsNullOrWhiteSpace(job.letter);
        At<Button>("OpenVacancy").IsEnabled = job != null;
    }

    Task OpenSelected()
    {
        var job = Selected;
        if (job != null && Regex.IsMatch(job.url, @"^https://(?:[a-z0-9-]+\.)*(?:hh\.ru|headhunter\.kg)/vacancy/[0-9]+$")) return Shell(job.url);
        return Task.FromResult(0);
    }

    static Task Shell(string target) { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); return Task.FromResult(0); }
    static Task Copy(string text) { if (!String.IsNullOrWhiteSpace(text)) Clipboard.SetText(text); return Task.FromResult(0); }

    Settings LoadSettings()
    {
        var file = Path.Combine(data, "settings.json");
        if (!File.Exists(file)) return new Settings();
        try { return json.Deserialize<Settings>(File.ReadAllText(file)) ?? new Settings(); }
        catch (ArgumentException) { return new Settings(); }
    }

    void SaveSettings()
    {
        settings.Node = Field("NodePath").Text;
        settings.Model = Model;
        settings.Resume = Field("ResumeUrl").Text;
        settings.Contact = Field("Contact").Text;
        settings.Links = Field("Links").Text;
        settings.ProtectedKey = Protect(Key);
        settings.ProtectedToken = Protect(At<PasswordBox>("HhToken").Password);
        File.WriteAllText(Path.Combine(data, "settings.json"), json.Serialize(settings));
    }

    static string Protect(string value)
    {
        return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
    }
    static string Unprotect(string value)
    {
        if (String.IsNullOrWhiteSpace(value)) return "";
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser)); }
        catch (CryptographicException) { return ""; }
        catch (FormatException) { return ""; }
    }
}





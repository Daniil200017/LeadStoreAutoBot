using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using OpenQA.Selenium;
using OpenQA.Selenium.Chrome;
using OpenQA.Selenium.Interactions;
using OpenQA.Selenium.Support.UI;
using LeadStoreAutoBot.Models;
using LeadStoreAutoBot.Resources;

namespace LeadStoreAutoBot.Services;

/// <summary>
/// Автоматизация Chrome через Selenium WebDriver.
///
/// ПЕРЕПИСАНО 2026-08-21 под CRM «Версия 2». Что изменилось на стороне сайта
/// (проверено вживую на crm.lead.store; остальные 8 сайтов тоже отвечают «Версия 2»):
///
///  1. Содержимое /admin/visit/rt уехало внутрь &lt;iframe id="visit-rt"&gt;.
///     Без SwitchTo().Frame страница для Selenium пустая — отсюда и были
///     «не найдена кнопка Добавить проект», и «существующих проектов: 0».
///  2. Element UI заменён на PrimeVue: el-button → p-button, el-checkbox →
///     p-checkbox-input, el-textarea__inner → p-textarea и так далее.
///  3. У полей больше нет id и label[for] — цепляемся за текст подписи и
///     ближайший input, всё в пределах div.p-dialog.
///  4. В таблице списка колонка «Название» стала пятой (была третьей).
///     Ищем её по заголовку, а не по номеру.
///
/// Тайминги — через профили <see cref="SeleniumSpeed"/>: «Бережно» спит как раньше,
/// «Быстро»/«Максимум» ждут наступления условия с откатом на сон.
/// </summary>
public class SeleniumService : IDisposable
{
    private IWebDriver? _driver;
    public bool IsStarted => _driver != null;

    public IWebDriver Driver => _driver ?? throw new InvalidOperationException("Driver не запущен.");

    /// <summary>Профиль скорости. По умолчанию — щадящий.</summary>
    public SeleniumSpeed Speed { get; set; } = SeleniumSpeed.Safe;

    /// <summary>Сколько раз ожидание не дождалось условия и ушло в откат (диагностика).</summary>
    public int WaitFallbacks { get; private set; }

    /// <summary>Запускать Chrome без окна. Используется самопроверкой.</summary>
    public bool Headless { get; set; }

    /// <summary>Куда писать диагностику. Ставится из BotRunner.</summary>
    public Action<string, LogLevel>? Log { get; set; }

    // ── Селекторы новой CRM ──────────────────────────────────────────────

    /// <summary>Рабочий фрейм, в котором живёт весь интерфейс проектов.</summary>
    private static readonly By Frame        = By.CssSelector("iframe#visit-rt");
    private static readonly By AddButton    = By.XPath("//button[.//span[normalize-space(text())='Добавить проект']]");
    /// <summary>Именно div.p-dialog: CSS сравнивает класс целиком и не цепляет p-dialog-mask.</summary>
    private static readonly By Dialog       = By.CssSelector("div.p-dialog");
    private static readonly By SelectOption = By.CssSelector(".p-select-option");
    private static readonly By Textarea     = By.CssSelector("textarea.p-textarea");
    private static readonly By RegionFilter = By.XPath(".//input[@placeholder='Фильтр по регионам']");

    // ── Тайминги ─────────────────────────────────────────────────────────

    private void Pause(int ms)
    {
        int v = (int)Math.Round(ms * Speed.Factor);
        if (v > 0) Thread.Sleep(v);
    }

    /// <summary>
    /// Ждёт условие. В «Бережно» просто спит fallbackMs. Иначе опрашивает и выходит
    /// сразу, как условие выполнилось; не дождался — досыпает и возвращает false.
    /// Никогда не бросает, кроме мёртвого браузера.
    /// </summary>
    private bool Await(Func<bool> condition, int timeoutMs, int fallbackMs, string what = "")
    {
        if (!Speed.SmartWaits)
        {
            if (fallbackMs > 0) Thread.Sleep(fallbackMs);
        }

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            try { if (condition()) return true; }
            catch (StaleElementReferenceException) { }
            catch (WebDriverException) { throw; }
            catch { }
            Thread.Sleep(40);
        }

        WaitFallbacks++;
        if (what.Length > 0)
            Log?.Invoke($"   ⏳ не дождался: {what} (за {timeoutMs} мс) — доспал по-старому", LogLevel.Dim);
        Pause(fallbackMs);
        return false;
    }

    private bool Displayed(By by)
    {
        foreach (var e in Driver.FindElements(by))
        {
            try { if (e.Displayed) return true; } catch { }
        }
        return false;
    }

    private static bool IsChecked(IWebElement cb)
    {
        try { return string.Equals(cb.GetDomProperty("checked"), "true", StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    private static bool ValueIs(IWebElement el, string expected)
    {
        try { return (el.GetDomProperty("value") ?? "") == expected; } catch { return false; }
    }

    /// <summary>
    /// Проставляет значение так, чтобы Vue его увидел: через нативный сеттер
    /// плюс события input/change. Простое el.value = x модель PrimeVue игнорирует.
    /// </summary>
    private void SetValue(IWebElement el, string value, bool alsoBlur = false)
    {
        try
        {
            el.Click();
            el.SendKeys(Keys.Control + "a");
            el.SendKeys(Keys.Backspace);
            el.SendKeys(value);
            if (alsoBlur) el.SendKeys(Keys.Tab);
        }
        catch (WebDriverException)
        {
            // Редкий fallback для невидимых полей тестового стенда.
            ((IJavaScriptExecutor)Driver).ExecuteScript(
                "var el=arguments[0],v=arguments[1];el.value=v;" +
                "el.dispatchEvent(new Event('input',{bubbles:true}));" +
                "el.dispatchEvent(new Event('change',{bubbles:true}));", el, value);
        }
        if (!Await(() => ValueIs(el, value), 3000, 100, "значение поля"))
            throw new InvalidOperationException("Поле не приняло значение; сохранение отменено.");
    }

    private void JsClick(IWebElement el)
        => ((IJavaScriptExecutor)Driver).ExecuteScript("arguments[0].click();", el);

    /// <summary>Настоящий клик мышью для PrimeVue-компонентов, которым недостаточно el.click().</summary>
    private void UserClick(IWebElement el)
    {
        ScrollTo(el);
        try { el.Click(); }
        catch (WebDriverException)
        {
            new Actions(Driver).MoveToElement(el).Pause(TimeSpan.FromMilliseconds(120)).Click().Perform();
        }
    }

    private void ScrollTo(IWebElement el)
    {
        try { ((IJavaScriptExecutor)Driver).ExecuteScript("arguments[0].scrollIntoView({block:'center'});", el); }
        catch { }
    }

    // ── Жизненный цикл ───────────────────────────────────────────────────

    public void Start()
    {
        if (_driver != null) return;
        var opts = new ChromeOptions();
        if (Headless)
        {
            opts.AddArgument("--headless=new");
            opts.AddArgument("--window-size=1600,1000");
        }
        else
        {
            opts.AddArgument("--start-maximized");
        }
        opts.AddArgument("--disable-notifications");
        opts.AddArgument("--disable-features=RendererCodeIntegrity");
        opts.AddExcludedArgument("enable-automation");
        opts.AddAdditionalOption("useAutomationExtension", false);

        var cachedDriver = FindCompatibleCachedDriver();
        var service = cachedDriver == null
            ? ChromeDriverService.CreateDefaultService()
            : ChromeDriverService.CreateDefaultService(Path.GetDirectoryName(cachedDriver)!, Path.GetFileName(cachedDriver));
        service.HideCommandPromptWindow = true;

        if (cachedDriver != null)
            Log?.Invoke($"   Использую локальный ChromeDriver {FileVersionInfo.GetVersionInfo(cachedDriver).FileVersion}", LogLevel.Dim);

        _driver = new ChromeDriver(service, opts);
    }

    /// <summary>
    /// Selenium Manager при обновлении Chrome может несколько минут молча искать
    /// драйвер в сети. Сначала используем уже скачанный драйвер той же major-версии.
    /// Если подходящего файла нет, сохраняем штатный механизм Selenium Manager.
    /// </summary>
    private static string? FindCompatibleCachedDriver()
    {
        try
        {
            var chromeCandidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Google", "Chrome", "Application", "chrome.exe"),
            };
            var chrome = chromeCandidates.FirstOrDefault(File.Exists);
            if (chrome == null) return null;

            var chromeVersion = FileVersionInfo.GetVersionInfo(chrome).FileVersion;
            if (!Version.TryParse(chromeVersion, out var parsed)) return null;

            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".cache", "selenium", "chromedriver", "win64");
            if (!Directory.Exists(root)) return null;

            return Directory.EnumerateDirectories(root)
                .Select(dir => new
                {
                    Dir = dir,
                    Version = Version.TryParse(Path.GetFileName(dir), out var version) ? version : null
                })
                .Where(x => x.Version?.Major == parsed.Major)
                .OrderByDescending(x => x.Version)
                .Select(x => Path.Combine(x.Dir, "chromedriver.exe"))
                .FirstOrDefault(File.Exists);
        }
        catch
        {
            return null;
        }
    }

    public void Quit()
    {
        try { _driver?.Quit(); } catch { }
        _driver = null;
    }

    public void Dispose() => Quit();

    // ── Работа с фреймом ─────────────────────────────────────────────────

    /// <summary>
    /// Переключается внутрь рабочего фрейма CRM. Всё, что делается после,
    /// ищется уже внутри него.
    /// </summary>
    private void EnterFrame(int timeoutMs = 25000)
    {
        try { WaitForFrame(timeoutMs); }
        catch (TimeoutException)
        {
            Log?.Invoke("⏳ CRM загружается медленно. Обновляю страницу один раз.", LogLevel.Warn);
            Driver.SwitchTo().DefaultContent();
            Driver.Navigate().Refresh();
            WaitForFrame(timeoutMs);
        }
    }

    private void WaitForFrame(int timeoutMs)
    {
        var d = Driver;
        d.SwitchTo().DefaultContent();

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            try
            {
                var f = d.FindElements(Frame).FirstOrDefault();
                if (f != null)
                {
                    d.SwitchTo().Frame(f);
                    return;
                }
            }
            catch (StaleElementReferenceException) { d.SwitchTo().DefaultContent(); }
            catch (NoSuchFrameException) { d.SwitchTo().DefaultContent(); }
            Thread.Sleep(120);
        }

        throw new TimeoutException(
            "не найден рабочий фрейм CRM (iframe#visit-rt) — страница не догрузилась или снова изменилась вёрстка");
    }

    private void LeaveFrame()
    {
        try { Driver.SwitchTo().DefaultContent(); } catch { }
    }

    // ── Вход ─────────────────────────────────────────────────────────────

    public void Login(string login, string password, string siteUrl)
    {
        var d = Driver;
        d.Navigate().GoToUrl($"{siteUrl}/login");
        Await(() => Displayed(By.Name("LoginForm[username]")), 15000, 2000, "поле логина");

        d.FindElement(By.Name("LoginForm[username]")).SendKeys(login);
        var pwd = d.FindElement(By.Name("LoginForm[password]"));
        pwd.SendKeys(password);
        pwd.SendKeys(Keys.Return);

        Await(() => !d.Url.Contains("login"), 15000, 3000, "уход со страницы логина");

        if (d.Url.Contains("login"))
            throw new InvalidOperationException("Неверный логин или пароль");
    }

    public void QuickLogin(string inviteUrl)
    {
        var d = Driver;
        d.Navigate().GoToUrl(inviteUrl);
        Await(() => ((IJavaScriptExecutor)d).ExecuteScript("return document.readyState")?.ToString() == "complete",
              15000, 3000);
        Pause(500);
    }

    // ── Список существующих проектов (для skip_dup) ──────────────────────

    /// <summary>
    /// Читает названия проектов из таблицы. Колонку ищем по заголовку «Название»:
    /// раньше она была третьей, в новой вёрстке пятая, и жёсткий nth-child(3)
    /// молча возвращал «Статус отправки».
    /// </summary>
    public HashSet<string> GetExistingProjectNames(string siteUrl)
    {
        var d = Driver;
        var result = new HashSet<string>();

        d.Navigate().GoToUrl($"{siteUrl}/admin/visit/rt");
        WaitForPage(d);
        EnterFrame();
        try
        {
            Await(() => Displayed(By.CssSelector("table thead th")), 20000, 2000, "заголовки таблицы");

            var headers = d.FindElements(By.CssSelector("table thead th"));
            int nameCol = -1;
            for (int i = 0; i < headers.Count; i++)
            {
                var t = (headers[i].Text ?? "").Trim();
                if (t.Contains("Название")) { nameCol = i + 1; break; }
            }

            if (nameCol < 1)
            {
                throw new InvalidOperationException("Не найдена колонка Название; список проектов не прочитан.");
            }

            if (!Await(() => d.FindElements(By.CssSelector("table tbody tr")).Count > 0, 20000, 300, "строки таблицы"))
                throw new InvalidOperationException("Таблица проектов не загрузилась.");
            var pages = new HashSet<string>();
            while (true)
            {
                string Fingerprint() => string.Join("|", d.FindElements(By.CssSelector("table tbody tr")).Select(r => r.Text));
                var before = Fingerprint();
                if (!pages.Add(before)) throw new InvalidOperationException("Повтор страницы при чтении проектов.");
                foreach (var cell in d.FindElements(By.CssSelector($"table tbody tr td:nth-child({nameCol})")))
                {
                    var t = cell.Text?.Trim();
                    if (!string.IsNullOrEmpty(t) && t != "Нет данных") result.Add(t);
                }
                var next = d.FindElements(By.CssSelector("button[aria-label='Следующая страница']")).FirstOrDefault();
                if (next == null || !next.Enabled || next.GetDomAttribute("aria-disabled") == "true") break;
                JsClick(next);
                if (!Await(() => Fingerprint() != before && d.FindElements(By.CssSelector("table tbody tr")).Count > 0,
                    20000, 200, "следующая страница"))
                    throw new InvalidOperationException("Не загрузилась следующая страница проектов.");
                if (pages.Count >= 10000) throw new InvalidOperationException("Слишком много страниц проектов.");
            }
        }
        finally { LeaveFrame(); }

        return result;
    }

    /// <summary>
    /// Точечная серверная сверка по названиям. Новая CRM открывает общий список с
    /// src=none и иногда показывает «0», хотя проекты существуют. Этот endpoint
    /// используется самой формой «Работа с несколькими проектами» и не зависит
    /// от фильтров таблицы.
    /// </summary>
    public HashSet<string> FindExistingProjectNames(string siteUrl, IEnumerable<string> projectNames, CancellationToken ct = default)
    {
        var requested = projectNames.Where(x => !string.IsNullOrWhiteSpace(x))
                                    .Distinct(StringComparer.Ordinal).ToArray();
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (requested.Length == 0) return result;

        var d = Driver;
        d.Navigate().GoToUrl($"{siteUrl}/admin/visit/rt");
        WaitForPage(d);
        EnterFrame();
        try
        {
            d.Manage().Timeouts().AsynchronousJavaScript = TimeSpan.FromSeconds(30);
            foreach (var chunk in requested.Chunk(40))
            {
                ct.ThrowIfCancellationRequested();
                // При сбое повторяем только текущие 40 имён. Уже проверенные блоки не запрашиваем.
                for (int attempt = 1; ; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    try { ReadChunk(chunk); break; }
                    catch (Exception ex) when (attempt < 3 && (ex is System.Text.Json.JsonException ||
                        ex.Message.Contains("HTTP 5") || ex.Message.Contains("HTTP 0") ||
                        ex.Message.Contains("HTTP 429") || ex.Message.Contains("Пустой ответ")))
                    {
                        Log?.Invoke($"⏳ CRM не ответила. Повторю проверку блока через {3 * attempt} с.", LogLevel.Warn);
                        if (ct.WaitHandle.WaitOne(3000 * attempt)) ct.ThrowIfCancellationRequested();
                    }
                }
            }

            void ReadChunk(string[] chunk)
            {
                var raw = ((IJavaScriptExecutor)d).ExecuteAsyncScript(@"
var names=arguments[0], done=arguments[arguments.length-1];
var token='';
try { token=decodeURIComponent((document.cookie.match(/(?:^|; )XSRF-TOKEN=([^;]*)/)||[])[1]||''); } catch(e) {}
fetch('/admin/visit/rt-project-group-load', {
  method:'POST', credentials:'same-origin',
  headers:{'Content-Type':'application/json','Accept':'application/json','X-XSRF-TOKEN':token},
  body:JSON.stringify({content:names.join('\n'),deleted:false})
}).then(function(r){return r.text().then(function(t){done(JSON.stringify({http:r.status,body:t}));});})
  .catch(function(e){done(JSON.stringify({http:0,error:String(e)}));});", new object[] { chunk }) as string;

                if (string.IsNullOrWhiteSpace(raw))
                    throw new InvalidOperationException("Пустой ответ точечной сверки проектов.");
                using var envelope = System.Text.Json.JsonDocument.Parse(raw);
                int http = envelope.RootElement.GetProperty("http").GetInt32();
                if (http < 200 || http >= 300)
                    throw new InvalidOperationException($"Точечная сверка вернула HTTP {http}.");
                var body = envelope.RootElement.GetProperty("body").GetString() ?? "";
                using var payload = System.Text.Json.JsonDocument.Parse(body);
                if (payload.RootElement.TryGetProperty("status", out var status) &&
                    string.Equals(status.GetString(), "Error", StringComparison.OrdinalIgnoreCase))
                {
                    var message = payload.RootElement.TryGetProperty("message", out var msg)
                        ? msg.ToString() : "неизвестная ошибка";

                    // Endpoint CRM обозначает нормальный результат «ничего не найдено»
                    // как status=Error. Для сверки это не ошибка: проект действительно
                    // отсутствует и его можно безопасно создавать.
                    if (message.Contains("Не найдено ни одного проекта", StringComparison.OrdinalIgnoreCase)
                        || message.Contains("проекты не найдены", StringComparison.OrdinalIgnoreCase))
                        return;

                    throw new InvalidOperationException("Точечная сверка отклонена CRM: " + message);
                }
                if (!payload.RootElement.TryGetProperty("projects", out var projects) ||
                    projects.ValueKind != System.Text.Json.JsonValueKind.Array)
                    throw new InvalidOperationException("CRM не вернула массив projects при точечной сверке.");
                foreach (var project in projects.EnumerateArray())
                {
                    if (!project.TryGetProperty("name", out var name) || string.IsNullOrWhiteSpace(name.GetString()))
                        throw new InvalidOperationException("CRM вернула проект без имени. Сверка неполная.");
                    result.Add(name.GetString()!);
                }
            }
        }
        finally { LeaveFrame(); }
        return result;
    }

    /// <summary>
    /// Возвращает внутренний id кабинета из iframe страницы «ГЦК API».
    /// Встроенная документация может отвечать 404, но CRM формирует её URL
    /// с корректным параметром uid.
    /// </summary>
    public int GetApiUserId(string siteUrl)
    {
        var d = Driver;
        d.Navigate().GoToUrl($"{siteUrl.TrimEnd('/')}/admin/visit/api");
        WaitForPage(d);

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            foreach (var frame in d.FindElements(By.TagName("iframe")))
            {
                var src = frame.GetDomAttribute("src") ?? "";
                var match = Regex.Match(src, @"[?&]uid=(\d+)", RegexOptions.IgnoreCase);
                if (match.Success && int.TryParse(match.Groups[1].Value, out var uid) && uid > 0)
                    return uid;
            }
            Thread.Sleep(500);
        }

        throw new InvalidOperationException("CRM не сообщила внутренний user_id кабинета.");
    }

    /// <summary>
    /// Читает доступных поставщиков прямо из текущей формы CRM. Это надёжнее
    /// статических настроек: набор B1/B2/B3 и B4/B8/B9 различается по кабинетам.
    /// Форма открывается только для чтения и закрывается без сохранения.
    /// </summary>
    public string[] GetAvailableOperatorPrefixes(string siteUrl, string sourceType)
    {
        var d = Driver;
        d.Navigate().GoToUrl($"{siteUrl.TrimEnd('/')}/admin/visit/rt");
        WaitForPage(d);
        EnterFrame();
        try
        {
            var addBtn = FindDisplayed(AddButton, 15000)
                ?? throw new InvalidOperationException(DescribeAddButtonFailure());
            JsClick(addBtn);
            Await(() => Displayed(Dialog), 15000, 500, "открытие формы для определения кабинета");
            var dlg = FindDisplayed(Dialog, 5000)
                ?? throw new InvalidOperationException("Форма проекта не открылась.");

            var sourceText = Constants.SourceDisplay(sourceType);
            var sel = dlg.FindElements(By.XPath(
                ".//span[normalize-space(text())='Источники сбора']/following::div[contains(@class,'p-select')][1]"))
                .FirstOrDefault() ?? throw new InvalidOperationException("Не найден выбор источника.");
            ScrollTo(sel);
            UserClick(sel);
            Await(() => Displayed(SelectOption), 8000, 300, "список источников");
            var option = d.FindElements(SelectOption).FirstOrDefault(o => (o.Text ?? "").Trim() == sourceText)
                ?? throw new InvalidOperationException($"Источник «{sourceText}» отсутствует в кабинете.");
            UserClick(option);
            Await(() => !Displayed(SelectOption), 5000, 200, "закрытие списка источников");
            Thread.Sleep(500);

            var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var prefix in new[] { "B1", "B2", "B3", "B4", "B8", "B9" })
                if (CheckboxByLabel(dlg, prefix) != null) available.Add(prefix);

            // В текущей CRM B4 — не отдельный «тип кабинета», а переключатель
            // взаимоисключающего набора. Пока B4 включён, B1/B2/B3 скрыты из DOM.
            // Для определения возможностей временно выключаем B4 и читаем форму
            // ещё раз. Диалог затем закрывается без сохранения.
            var b4 = CheckboxByLabel(dlg, "B4");
            if (b4 != null && IsChecked(b4))
            {
                SetCheckbox(b4, false, "B4");
                Await(() => new[] { "B1", "B2", "B3" }.Any(p => CheckboxByLabel(dlg, p) != null),
                    5000, 150, "перестройка списка операторов после B4");
                foreach (var prefix in new[] { "B1", "B2", "B3", "B4", "B8", "B9" })
                    if (CheckboxByLabel(dlg, prefix) != null) available.Add(prefix);
            }

            var cancel = dlg.FindElements(By.XPath(
                ".//button[.//span[normalize-space(text())='Отмена']]"))
                .FirstOrDefault(b => b.Displayed);
            if (cancel != null) JsClick(cancel);

            return available.OrderBy(x => x).ToArray();
        }
        finally { LeaveFrame(); }
    }

    internal static string[] MissingOperators(HashSet<string> names, string name, string[] operators)
        => names.Contains(name) ? [] : operators.Where(op => !names.Contains(op + "_" + name)).ToArray();

    internal static bool ProjectExists(HashSet<string> names, string name, string[] operators)
        => names.Contains(name) || (operators.Length > 0 && operators.All(op => names.Contains(op + "_" + name)));

    internal static bool AnyProjectExists(HashSet<string> names, string name)
        => names.Contains(name) || new[] { "B1", "B2", "B3", "B4", "B8" }.Any(op => names.Contains(op + "_" + name));

    // ── Создание проекта ─────────────────────────────────────────────────

    /// <summary>Поле по тексту подписи внутри диалога.</summary>
    private static IWebElement? FieldInput(IWebElement dlg, string label)
        => dlg.FindElements(By.XPath($".//span[normalize-space(text())='{label}']/following::input[1]"))
              .FirstOrDefault();

    /// <summary>Галка по её подписи (B1..B8, Пн...Вс).</summary>
    private static IWebElement? CheckboxByLabel(IWebElement dlg, string label)
        => dlg.FindElements(By.XPath($".//label[span[normalize-space(text())='{label}']]//input[@type='checkbox']"))
              .FirstOrDefault();

    /// <summary>Ставит галку в нужное состояние и убеждается, что оно применилось.</summary>
    private void SetCheckbox(IWebElement cb, bool want, string label)
    {
        if (IsChecked(cb) == want) return;
        ScrollTo(cb);
        JsClick(cb);
        if (!Await(() => IsChecked(cb) == want, 2500, 200, $"галка {label}"))
            throw new InvalidOperationException($"Галка «{label}» не переключилась; сохранение отменено.");
    }

    public void CreateProject(
        string phone, string phoneType, string sourceType, string tag,
        string[] regions, int limit, string[] days, string site, string siteUrl,
        string[]? operatorPrefixes = null)
    {
        var d = Driver;
        var projectName = $"{phone}_{site}_{phoneType}";

        // ── Страница со списком ──────────────────────────────────────────
        bool alreadyHere = false;
        if (Speed.ReusePage)
        {
            try
            {
                if (d.Url.Contains("/admin/visit/rt"))
                {
                    EnterFrame();
                    alreadyHere = !Displayed(Dialog) && Displayed(AddButton);
                    if (!alreadyHere) LeaveFrame();
                }
            }
            catch { alreadyHere = false; LeaveFrame(); }
        }

        if (!alreadyHere)
        {
            d.Navigate().GoToUrl($"{siteUrl}/admin/visit/rt");
            WaitForPage(d);
            EnterFrame();
            Await(() => Displayed(AddButton), 20000, 1500, "кнопка Добавить проект");
        }

        try
        {
            // ── Кнопка «Добавить проект» ─────────────────────────────────
            var addBtn = FindDisplayed(AddButton, 15000)
                ?? throw new InvalidOperationException(DescribeAddButtonFailure());
            JsClick(addBtn);

            // ── Диалог ───────────────────────────────────────────────────
            Await(() => Displayed(Dialog), 15000, 2000, "открытие диалога");
            var dlg = FindDisplayed(Dialog, 5000)
                ?? throw new InvalidOperationException("диалог создания проекта не открылся");

            ArmSaveWatch();

            // ── Тег ──────────────────────────────────────────────────────
            var tagInput = FieldInput(dlg, "Тег")
                ?? throw new InvalidOperationException("не найдено поле «Тег» в форме создания");
            ScrollTo(tagInput);
            SetValue(tagInput, tag);
            Await(() => ValueIs(tagInput, tag), 3000, 300, "значение поля Тег");

            // ── Название проекта ─────────────────────────────────────────
            var nameInput = FieldInput(dlg, "Название проекта")
                ?? throw new InvalidOperationException("не найдено поле «Название проекта»");
            ScrollTo(nameInput);
            SetValue(nameInput, projectName);
            Await(() => ValueIs(nameInput, projectName), 3000, 300, "значение поля Название");

            // ── Источники сбора ──────────────────────────────────────────
            var sourceText = Constants.SourceDisplay(sourceType);
            {
                var sel = dlg.FindElements(By.XPath(
                    ".//span[normalize-space(text())='Источники сбора']" +
                    "/following::div[contains(@class,'p-select')][1]")).FirstOrDefault();
                if (sel != null)
                {
                    ScrollTo(sel);
                    UserClick(sel);
                    if (!Await(() => Displayed(SelectOption), 8000, 800, "список источников"))
                        throw new InvalidOperationException("Список источников не открылся.");

                    // Точное совпадение: «Сайты» не должно попасть в «Ретро сайты».
                    var opt = d.FindElements(SelectOption)
                               .FirstOrDefault(o => (o.Text ?? "").Trim() == sourceText);
                    if (opt != null)
                    {
                        UserClick(opt);
                        if (!Await(() => !Displayed(SelectOption), 5000, 400, "закрытие списка источников"))
                            throw new InvalidOperationException("Список источников не закрылся после выбора.");
                    }
                    else
                    {
                        throw new InvalidOperationException($"В списке источников нет пункта «{sourceText}».");
                    }
                }
                else throw new InvalidOperationException("Не найден выбор источника; сохранение отменено.");
                if (!Await(() =>
                {
                    var label = sel.GetDomAttribute("aria-label") ?? sel.Text;
                    return label.Trim() == sourceText;
                }, 5000, 200, "выбор источника"))
                    throw new InvalidOperationException("Источник не переключился; сохранение отменено.");
            }

            // ── Регионы ──────────────────────────────────────────────────
            if (regions.Length > 0) SelectRegions(dlg, regions);

            // ── Домены / номера ──────────────────────────────────────────
            Await(() => Displayed(Textarea), 8000, 500, "поле доменов/номеров");
            var ta = dlg.FindElements(Textarea).FirstOrDefault(t => t.Displayed);
            var contentValue = sourceType is "sites" or "retro_sites" ? site : phone;
            if (ta != null)
            {
                ScrollTo(ta);
                // Новая CRM собирает вложенный complex.{calls|hosts|sms}.content
                // только после ухода фокуса из textarea и debounce парсера.
                SetValue(ta, contentValue, alsoBlur: true);
                if (!Await(() => ValueIs(ta, contentValue), 3000, 300, "значение поля доменов/номеров"))
                    throw new InvalidOperationException("Список доменов/номеров не заполнился; сохранение отменено.");
                Thread.Sleep(900); // debounce парсера CRM не зависит от профиля скорости
            }
            else
            {
                throw new InvalidOperationException("Не найдено поле для доменов/номеров.");
            }

            // ── Лимит в день ─────────────────────────────────────────────
            var limitInput = FieldInput(dlg, "Лимит в день");
            if (limitInput == null) throw new InvalidOperationException("Не найдено поле лимита.");
            if (limitInput != null)
            {
                ScrollTo(limitInput);
                // p-inputnumber обновляет модель только по blur. Без него в
                // rt-project-save уходило прежнее значение (проверено перехватом запроса).
                SetValue(limitInput, limit.ToString(), alsoBlur: true);
                Await(() => ValueIs(limitInput, limit.ToString()), 3000, 300, "значение лимита");
            }

            // ── Дни получения номеров ────────────────────────────────────
            var needDays = days.Where(Constants.DayLabels.ContainsKey)
                               .Select(k => Constants.DayLabels[k]).ToHashSet();
            foreach (var lbl in Constants.DayLabels.Values)
            {
                var cb = CheckboxByLabel(dlg, lbl);
                if (cb == null) throw new InvalidOperationException($"Не найден день {lbl}.");
                SetCheckbox(cb, needDays.Contains(lbl), lbl);
            }

            // ── Источник данных (операторы) ──────────────────────────────
            // CRM может менять значения по умолчанию, поэтому явно выставляем
            // все известные галки. B8 пока не предлагается в приложении и выключается.
            var wantOps = (operatorPrefixes != null && operatorPrefixes.Length > 0)
                ? operatorPrefixes
                : new[] { "B1", "B2", "B3" };

            // B4 и B1/B2/B3 взаимоисключающие: включённый B4 скрывает старую
            // тройку. Сначала снимаем конфликтующий режим и ждём перестройки DOM.
            var wantsB4 = wantOps.Contains("B4", StringComparer.OrdinalIgnoreCase);
            var wantsLegacy = wantOps.Any(x => x is "B1" or "B2" or "B3");
            var initialB4 = CheckboxByLabel(dlg, "B4");
            if (wantsLegacy && initialB4 != null && IsChecked(initialB4))
            {
                SetCheckbox(initialB4, false, "B4");
                if (!Await(() => new[] { "B1", "B2", "B3" }.Any(p => CheckboxByLabel(dlg, p) != null),
                    5000, 150, "появление B1/B2/B3"))
                    throw new InvalidOperationException("После выключения B4 не появились B1/B2/B3.");
            }
            if (wantsB4)
            {
                foreach (var legacy in new[] { "B1", "B2", "B3" })
                {
                    var legacyCb = CheckboxByLabel(dlg, legacy);
                    if (legacyCb != null && IsChecked(legacyCb)) SetCheckbox(legacyCb, false, legacy);
                }
            }

            // B4 ставим последним: после его включения B1/B2/B3 исчезают из DOM.
            var operatorOrder = wantsB4
                ? new[] { "B1", "B2", "B3", "B8", "B9", "B4" }
                : new[] { "B4", "B1", "B2", "B3", "B8", "B9" };
            foreach (var opName in operatorOrder)
            {
                var cb = CheckboxByLabel(dlg, opName);
                if (cb == null)
                {
                    if (Array.IndexOf(wantOps, opName) >= 0)
                        throw new InvalidOperationException(
                            $"Оператор {opName} недоступен в этом аккаунте для выбранного источника.");
                    continue;
                }
                SetCheckbox(cb, Array.IndexOf(wantOps, opName) >= 0, opName);
            }

            // ── Сохранить ────────────────────────────────────────────────
            // Тип источника может перестроить форму и сбросить её модель.
            SetValue(tagInput, tag);
            SetValue(nameInput, projectName);
            if (!ValueIs(tagInput, tag) || !ValueIs(nameInput, projectName) || ta == null || !ValueIs(ta, contentValue))
                throw new InvalidOperationException("Поля формы сбросились; сохранение отменено.");
            Pause(300);
            var saveBtn = dlg.FindElements(By.XPath(
                    ".//button[.//span[normalize-space(text())='Сохранить']]"))
                .FirstOrDefault(b => b.Displayed && b.Enabled && !(b.GetDomAttribute("class") ?? "").Contains("p-disabled"))
                ?? throw new InvalidOperationException("кнопка «Сохранить» не найдена или недоступна");

            ScrollTo(saveBtn);
            Pause(300);
            try { JsClick(saveBtn); }
            catch (Exception ex) { throw new UnconfirmedSaveException("Неизвестен результат нажатия Сохранить: " + ex.Message); }

            // Раньше признаком успеха считался закрывшийся диалог — и это враньё:
            // 2026-08-21 бот отрапортовал «создано 3», а в CRM было пусто.
            // Теперь смотрим, что ответил сервер на rt-project-save.
            try { VerifySaveResponse(projectName); }
            catch (UnconfirmedSaveException verifyError)
            {
                try
                {
                    var names = FindExistingProjectNames(siteUrl,
                        new[] { projectName }.Concat(wantOps.Select(op => op + "_" + projectName)));
                    if (!ProjectExists(names, projectName, wantOps))
                        throw new UnconfirmedSaveException("Сохранение не подтверждено списком проектов; повтор отключён. " + verifyError.Message);
                    Log?.Invoke("   ✓ Сохранение подтверждено обновлённым списком CRM.", LogLevel.Dim);
                    return;
                }
                catch (UnconfirmedSaveException) { throw; }
                catch (Exception ex) { throw new UnconfirmedSaveException("Не удалось проверить сохранение: " + ex.Message); }
            }

            if (!Await(() => !Displayed(Dialog), 20000, 2000, "закрытие диалога после Сохранить"))
                Log?.Invoke("   ⚠ Диалог не закрылся после «Сохранить» — проверь проект в CRM.", LogLevel.Warn);
        }
        finally
        {
            if (!Speed.ReusePage) LeaveFrame();
        }
    }


    // ── Проверка ответа сервера на «Сохранить» ───────────────────────────
    //
    // Закрывшийся диалог НЕ означает, что проект создан: 2026-08-21 бот отчитался
    // «создано 3», а в CRM было пусто. Поэтому вешаем перехватчик на запрос
    // rt-project-save и смотрим, что реально ответил сервер.

    private const string SaveWatchScript = @"
(function(){
  if (!window.__lsbWatch) {
    var W = { last: null };
    window.__lsbWatch = W;
    var isSave = function(u){ return String(u||'').indexOf('project-save') >= 0; };
    // После обновления CRM textarea продолжает менять верхнее поле content,
    // а сервер валидирует новое complex.{hosts|calls|sms}.content. Интерфейс
    // сайта не всегда синхронизирует эти два поля даже после blur, поэтому
    // перед отправкой приводим payload к формату текущего API.
    var normalize = function(body){
      try {
        if (typeof body !== 'string' || !body) return body;
        var j = JSON.parse(body), kind = String(j.type || '');
        if (!j.complex || !j.complex[kind] || typeof j.content !== 'string') return body;
        j.complex[kind].content = j.content;
        j.complex[kind].cnt = j.content.split(/\r?\n/).filter(function(x){ return x.trim(); }).length;
        if (kind === 'sms' && typeof j.regular_value === 'string')
          j.complex[kind].regular_value = j.regular_value;
        return JSON.stringify(j);
      } catch(e) { return body; }
    };

    var of = window.fetch;
    if (of) {
      window.fetch = function(u, o){
        var args = Array.prototype.slice.call(arguments);
        try {
          var url = u && u.url ? u.url : u;
          if (isSave(url)) {
            if (o && typeof o.body === 'string') {
              o = Object.assign({}, o, { body: normalize(o.body) });
              args[1] = o;
            }
            W.request = String(o && o.body || '').slice(0, 2400);
            var p = of.apply(this, args);
            p.then(function(r){
              try { r.clone().text().then(function(t){
                W.last = { status: r.status, body: String(t).slice(0, 1200) };
              }); } catch(e) { W.last = { status: r.status, body: '' }; }
            });
            return p;
          }
        } catch(e){}
        return of.apply(this, args);
      };
    }

    var oo = XMLHttpRequest.prototype.open, os = XMLHttpRequest.prototype.send;
    XMLHttpRequest.prototype.open = function(m, u){ this.__lsbUrl = String(u); return oo.apply(this, arguments); };
    XMLHttpRequest.prototype.send = function(b){
      var x = this;
      try {
        if (isSave(x.__lsbUrl)) {
          b = normalize(b);
          W.request = String(b || '').slice(0, 2400);
          x.addEventListener('loadend', function(){
            W.last = { status: x.status, body: String(x.responseText || '').slice(0, 1200) };
          });
        }
      } catch(e){}
      return os.call(this, b);
    };
  }
  window.__lsbWatch.last = null;   // взводим заново перед каждым сохранением
  window.__lsbWatch.request = '';
  return true;
})();";

    /// <summary>Ставит (или перевзводит) перехватчик ответа на сохранение.</summary>
    private void ArmSaveWatch()
    {
        try { ((IJavaScriptExecutor)Driver).ExecuteScript(SaveWatchScript); }
        catch (Exception ex) { throw new InvalidOperationException("Не удалось включить проверку сохранения; отправка отменена.", ex); }
    }

    /// <summary>Ответ сервера на сохранение, если он уже пришёл.</summary>
    private string? ReadSaveResult()
    {
        try
        {
            return ((IJavaScriptExecutor)Driver).ExecuteScript(
                "return window.__lsbWatch && window.__lsbWatch.last ? JSON.stringify(window.__lsbWatch.last) : null;")
                as string;
        }
        catch { return null; }
    }

    private bool SaveRequestWasObserved()
    {
        try
        {
            return (bool)((IJavaScriptExecutor)Driver).ExecuteScript(
                "return !!(window.__lsbWatch && window.__lsbWatch.request);");
        }
        catch { return false; }
    }

    internal string GetLastSaveRequestForDiagnostics()
    {
        try
        {
            return ((IJavaScriptExecutor)Driver).ExecuteScript(
                "return String(window.__lsbWatch && window.__lsbWatch.request || '');") as string ?? "";
        }
        catch { return ""; }
    }

    /// <summary>
    /// Разбирает ответ сервера. Бросает, если сервер отказал — иначе бот
    /// рапортует об успехе там, где ничего не создалось.
    /// </summary>
    private void VerifySaveResponse(string projectName)
    {
        string? raw = null;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 20000)
        {
            raw = ReadSaveResult();
            if (raw != null) break;
            Thread.Sleep(120);
        }

        if (raw == null)
        {
            var sent = SaveRequestWasObserved() ? "запрос замечен" : "запрос не замечен";
            throw new UnconfirmedSaveException($"{projectName}: нет ответа на сохранение ({sent}). Результат неизвестен; автоматический повтор отключён.");
        }

        int status = 0;
        string body = "";
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("status", out var st)) status = st.GetInt32();
            if (doc.RootElement.TryGetProperty("body", out var bd)) body = bd.GetString() ?? "";
        }
        catch { }

        ValidateSaveResponse(status, body);
        Log?.Invoke($"   ↩ CRM подтвердила сохранение (HTTP {status})", LogLevel.Dim);
    }

    internal static void ValidateSaveResponse(int status, string body)
    {
        if (status <= 0 || status >= 500)
            throw new UnconfirmedSaveException($"Сохранение не подтверждено (HTTP {status}); повтор отключён.");
        if (status >= 400)
            throw new InvalidOperationException($"сервер отказал при сохранении (HTTP {status})");
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out var error) &&
                    error.ValueKind != System.Text.Json.JsonValueKind.Null &&
                    error.ValueKind != System.Text.Json.JsonValueKind.False &&
                    error.ToString() is not "" and not "0")
                    throw new InvalidOperationException("сервер отказал при сохранении: " + error.ToString()[..Math.Min(300, error.ToString().Length)]);
                if (root.TryGetProperty("success", out var success))
                {
                    if (success.ValueKind == System.Text.Json.JsonValueKind.True) return;
                    if (success.ValueKind == System.Text.Json.JsonValueKind.False)
                        throw new InvalidOperationException("сервер отказал при сохранении: success=false");
                }
                if (root.TryGetProperty("status", out var resultStatus) &&
                    resultStatus.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    if (string.Equals(resultStatus.GetString(), "success", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(resultStatus.GetString(), "ok", StringComparison.OrdinalIgnoreCase))
                        return;
                    var message = root.TryGetProperty("message", out var msg) ? msg.ToString() : resultStatus.ToString();
                    throw new InvalidOperationException("сервер отказал при сохранении: " + message);
                }
            }
        }
        catch (System.Text.Json.JsonException) { }
        var sample = (body ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (sample.Length > 240) sample = sample[..240];
        throw new UnconfirmedSaveException($"CRM вернула неподтверждённый ответ HTTP {status}: «{sample}». Успех не засчитан, повтор отключён.");
    }

    /// <summary>Отмечает регионы в дереве: фильтр → раскрыть округ → поставить галку.</summary>
    private void SelectRegions(IWebElement dlg, string[] regions)
    {
        var d = Driver;
        try
        {
            var filter = dlg.FindElements(RegionFilter).FirstOrDefault();
            if (filter == null)
            {
                throw new InvalidOperationException("Не найден фильтр по регионам.");
            }
            ScrollTo(filter);

            foreach (var region in regions)
            {
                SetValue(filter, region);

                // После фильтра дерево показывает федеральный округ — его надо раскрыть.
                Await(() => dlg.FindElements(By.CssSelector(".p-tree-node-label"))
                               .Any(l => (l.Text ?? "").Trim().Length > 0), 6000, 700);

                var targetLabel = dlg.FindElements(By.CssSelector(".p-tree-node-label"))
                    .FirstOrDefault(l => (l.GetDomProperty("textContent") ?? "").Trim() == region);
                IWebElement? district = targetLabel?.FindElements(By.XPath(
                    "./ancestor::div[contains(concat(' ',normalize-space(@class),' '),' district ')][1] | " +
                    "./ancestor::li[contains(concat(' ',normalize-space(@class),' '),' p-tree-node ')][last()]"))
                    .FirstOrDefault();
                if (district == null)
                {
                    Await(() => dlg.FindElements(By.CssSelector(".p-tree-node-label"))
                        .Count(l => l.Displayed && (l.Text ?? "").Contains("федеральный округ", StringComparison.OrdinalIgnoreCase)) == 1,
                        6000, 200, "фильтрация округа");
                    var districtLabel = dlg.FindElements(By.CssSelector(".p-tree-node-label"))
                        .FirstOrDefault(l => l.Displayed && (l.Text ?? "").Contains("федеральный округ", StringComparison.OrdinalIgnoreCase));
                    district = districtLabel?.FindElements(By.XPath(
                        "./ancestor::li[contains(concat(' ',normalize-space(@class),' '),' p-tree-node ')][last()]"))
                        .FirstOrDefault();
                }
                var tog = district?.FindElements(By.CssSelector("button.p-tree-node-toggle-button"))
                    .FirstOrDefault(t => t.Displayed);
                if (tog == null) throw new InvalidOperationException($"Не удалось раскрыть округ для региона {region}.");
                bool regionAlreadyVisible = targetLabel?.Displayed == true;
                if (!regionAlreadyVisible) JsClick(tog);

                bool found = Await(() => dlg.FindElements(By.CssSelector(".p-tree-node-label"))
                                            .Any(l => l.Displayed && (l.Text ?? "").Trim() == region), 6000, 500);
                if (!found)
                {
                    throw new InvalidOperationException($"Регион «{region}» не найден в дереве.");
                }

                var label = dlg.FindElements(By.CssSelector(".p-tree-node-label"))
                               .FirstOrDefault(l => (l.Text ?? "").Trim() == region);
                if (label == null) throw new InvalidOperationException($"Не найден регион {region}.");

                ScrollTo(label);
                var row = label.FindElements(By.XPath("./ancestor::div[contains(@class,'p-tree-node-content')][1]"))
                               .FirstOrDefault();
                var box = row?.FindElements(By.CssSelector("input[type=checkbox]"))
                              .FirstOrDefault()
                    ?? throw new InvalidOperationException($"Не найдена галка региона {region}.");
                SetCheckbox(box, true, region);
            }

            SetValue(filter, "");
            Pause(250);
        }
        catch (WebDriverException) { throw; }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Не удалось выставить регионы: {ex.Message}", ex);
        }
    }

    // ── Поиск и диагностика ──────────────────────────────────────────────

    private IWebElement? FindDisplayed(By by, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            try
            {
                foreach (var el in Driver.FindElements(by))
                    if (el.Displayed) return el;
            }
            catch (WebDriverException) { throw; }
            catch { }
            Thread.Sleep(120);
        }
        return null;
    }

    /// <summary>Кнопки нет — собираем всё, что поможет починить селектор.</summary>
    private string DescribeAddButtonFailure()
    {
        var texts = new List<string>();
        try
        {
            foreach (var el in Driver.FindElements(By.CssSelector("button, a, [role='button']")))
            {
                if (texts.Count >= 40) break;
                try
                {
                    if (!el.Displayed) continue;
                    var t = (el.Text ?? "").Trim()
                             .Replace(Environment.NewLine, " ")
                             .Replace(char.ToString((char)10), " ");
                    if (t.Length is > 0 and < 60 && !texts.Contains(t)) texts.Add(t);
                }
                catch { }
            }
        }
        catch { }

        string dump = DumpPage("add-button-not-found");

        Log?.Invoke("❌ Не нашёл кнопку «Добавить проект» внутри рабочего фрейма CRM.", LogLevel.Err);
        Log?.Invoke($"   Адрес страницы: {SafeUrl()}", LogLevel.Dim);
        Log?.Invoke(texts.Count > 0
            ? "   Кнопки, которые видно: " + string.Join(" | ", texts)
            : "   Кликабельных элементов не видно вообще (фрейм не догрузился?).", LogLevel.Warn);
        if (dump.Length > 0)
            Log?.Invoke($"   Сохранил страницу и скриншот: {dump} — пришли их разработчику.", LogLevel.Warn);

        return "не найдена кнопка «Добавить проект» — похоже, снова изменилась вёрстка CRM (подробности в логе)";
    }

    private string SafeUrl() { try { return Driver.Url; } catch { return "?"; } }

    /// <summary>Сохраняет HTML и скриншот рядом с exe. Возвращает имена файлов или "".</summary>
    public string DumpPage(string reason)
    {
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var baseName = $"crm-dump-{reason}-{stamp}";
            var dir = AppPaths.BaseDirectory;

            try
            {
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, baseName + ".html"),
                                            Driver.PageSource, System.Text.Encoding.UTF8);
            }
            catch { }

            try
            {
                if (Driver is ITakesScreenshot shot)
                    shot.GetScreenshot().SaveAsFile(System.IO.Path.Combine(dir, baseName + ".png"));
            }
            catch { }

            return baseName + ".html / .png";
        }
        catch { return ""; }
    }

    private void WaitForPage(IWebDriver d, int timeoutSec = 20)
    {
        try
        {
            new WebDriverWait(d, TimeSpan.FromSeconds(timeoutSec)).Until(drv =>
                ((IJavaScriptExecutor)drv).ExecuteScript("return document.readyState")?.ToString() == "complete");
        }
        catch { }
        Pause(500);
    }
}

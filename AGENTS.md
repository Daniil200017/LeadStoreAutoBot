# AGENTS.md — LeadStoreAutoBot (C# / WPF)

## Актуализация 2026-10-13, локальная версия 2.5.0

- API-профиль обновлён под лимит 100 req/s: 32 потока, общий интервал 10 мс,
  пользовательский диапазон 1..50, внутренний предел 64.
- Старый неизменённый профиль 5/120 автоматически мигрирует на 32/10.
- При fatal/GaveUp очередь больше не извлекает и не теряет по одному заданию на воркер.

Ниже есть исторические описания, не отражающие последние исправления:
- Все профили Await теперь проверяют условие, в том числе safe.
- Числовой лимит вводится через SendKeys и Tab (реальный выход из поля).
- Отсутствующий источник, лимит, поле содержимого или день отменяет сохранение.
- Список проектов читается с пагинацией. CRM добавляет B1_/B2_/B3_ к имени;
  полное подтверждение требует всех выбранных операторов, проверка дублей — любого.
- Неопределённый ответ — UnconfirmedSaveException. Сверяем список; если сохранение
  не подтверждено, автоповтора нет, Google-ячейка не окрашивается. Ошибка HTTP 200
  с HTML/пустым телом не означает успех. Сбой проверки дублей отменяет запуск.
- Итоговая сверка идёт перед итоговой статистикой. Пропавшее подтверждение
  переводится в unknown, а не в красную ячейку.
- Живая проверка через браузер: создан неактивный B1_AUTOBOT_CHECK_20260908
  (id 15103096, TEST-08.09, звонки, лимит 1); после перезагрузки присутствует.
  Это проверка формы, не полный Selenium-прогон на живом аккаунте.
- Источники: Сайты, Звонки, СМС, Ретро сайты, Ретро звонки. Проверять выбранное
  значение через aria-label комбобокса. Для sites/retro_sites в textarea идёт
  домен строки, для остальных типов — номер. В API разрешены только Сайты/Звонки.
- На живом PrimeVue вызов JavaScript `element.click()` открывал список, но не
  выбирал option. Для p-select и p-select-option используется UserClick:
  нативный WebDriver Click, затем Actions как fallback; закрытие списка обязательно.
- selenium_parallel: 1..4 независимых Chrome. Очередь не пересекается; обычные
  ошибки идут в один повтор, потеря окна или неизвестный результат останавливает
  выдачу новых задач. Уже начатые окна завершают текущую задачу.
- Первый стендовый прогон: 9/9, safe 10.9, fast 2.5, max 2.2 с/проект.
  После последних правок Windows блокирует запуск EXE и DLL политикой управления
  приложениями (0x800711C7); финальный повтор тестов не выполнен. Не объявлять
  итоговую версию полностью проверенной и не отключать политику Windows.


Этот файл — память для AI-агентов (Devin/Claude/Cursor), работающих с C#-портом
LeadStore Bot. Всё, что нужно знать про сборку, архитектуру и сделанные правки.

> Корневой `../CLAUDE.md` описывает старую Python-версию. **Активная разработка
> ведётся здесь, в `csharp/`.**

---

## 1. Структура проекта

```
csharp/
├── LeadStoreAutoBot.sln
├── LeadStoreAutoBot_Setup.iss      # Inno Setup-скрипт установщика
├── LeadStoreAutoBot_Setup.exe      # Готовый установщик (артефакт сборки)
├── build_installer.bat             # Полный пайплайн: publish + iscc
└── LeadStoreAutoBot/
    ├── App.xaml(.cs)               # Точка входа, ResourceDictionaries
    ├── MainWindow.xaml(.cs)        # Окно + табы (RadioButton-вкладки)
    ├── Models/
    │   ├── PhoneRecord.cs          # ObservableObject, поля: Site/Op/Mg/Status/...
    │   ├── BotConfig.cs
    │   ├── ProjectInfo.cs
    │   ├── SessionHistory.cs
    │   ├── ThemePreset.cs
    │   └── Api/                    # DTO для prostats API
    ├── ViewModels/
    │   ├── MainViewModel.cs        # Главная VM (Records, Logs, Start/Pause/Stop)
    │   ├── ViewModelBase.cs
    │   ├── DayItem.cs / RegionItem.cs
    ├── Views/
    │   ├── MainTab.xaml(.cs)       # Лог + статистика + кнопки запуска
    │   ├── TableTab.xaml(.cs)      # DataGrid с записями
    │   ├── SettingsTab.xaml(.cs)
    │   ├── SettingsPanel.xaml(.cs) # Левая панель главной
    │   ├── HistoryTab.xaml(.cs)
    │   └── HelpTab.xaml(.cs)
    ├── Services/
    │   ├── BotRunner.cs            # Главная оркестрация (Selenium + API режимы)
    │   ├── SeleniumService.cs
    │   ├── ProstatsApi.cs
    │   ├── GoogleSheetsService.cs
    │   ├── ConfigService.cs / HistoryService.cs / LogService.cs
    │   ├── ThemeService.cs / SoundService.cs / AppPaths.cs
    │   └── BouncyCastleRsa.cs      # JWT для Google Service Account
    ├── Themes/
    │   ├── DefaultBrushes.xaml     # Кисти темы (Bg/Bg2/Bg3/Text/Accent...)
    │   └── Styles.xaml             # Card, MutedText, TabRadio и т.п.
    ├── Helpers/
    │   └── Converters.cs           # BoolToVis, InverseBool, StatusToBrush
    └── Resources/                  # Constants (Sites, Days, RegionCodes), сэмплы
```

UI-фреймворк: **WPF + WPF-UI (`<ui:ControlsDictionary/>`) + CommunityToolkit.Mvvm**.

---

## 2. Команды (всегда выполнять из `csharp/`)

### Билд (быстрая проверка компиляции)
```bash
dotnet build LeadStoreAutoBot.sln -c Debug -v minimal
```
Артефакт: `LeadStoreAutoBot/bin/Debug/net9.0-windows/win-x64/LeadStoreAutoBot.exe`

### Publish — single-file self-contained (для установщика)
```bash
dotnet publish LeadStoreAutoBot/LeadStoreAutoBot.csproj \
  -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:IncludeAllContentForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true \
  -v minimal
```
Артефакт: `LeadStoreAutoBot/bin/Release/net9.0-windows/win-x64/publish/LeadStoreAutoBot.exe` (~92 МБ)

### Сборка установщика (Inno Setup)
```bash
"/c/Program Files (x86)/Inno Setup 6/iscc.exe" LeadStoreAutoBot_Setup.iss
```
Артефакт: `csharp/LeadStoreAutoBot_Setup.exe` (~88 МБ)

### Полный пайплайн одной командой
```bash
cmd.exe /c build_installer.bat
```
**ВАЖНО**: bat-файл заканчивается `pause` — при запуске из агента уходит фоном
и не возвращает контроль. Лучше выполнять `dotnet publish` и `iscc` по
отдельности (см. выше).

---

## 3. Сделанные изменения в этой сессии (2026-05-08)

### 3.1 «Живая» подсветка строк во вкладке Таблица + автоскролл

**Что было**: при старте бота в режиме Google Sheets таблица в UI оставалась
пустой; статусы строк (`active/ok/err/dup/skip`) не отрисовывались, потому что
`BotRunner` грузил записи в локальный `workRecs`, а UI смотрел в свой
`MainViewModel.Records` — это были **разные экземпляры** `PhoneRecord`.

**Решение**:
- В `Services/BotRunner.cs` → `BotRunCallbacks` добавлен колбэк
  `Action<IReadOnlyList<PhoneRecord>>? RowsLoaded`. Он вызывается сразу после
  загрузки Sheets (и в Selenium, и в API режиме) и передаёт **те самые
  экземпляры**, которые потом будут красить через `RowStatusChanged`.
- В `ViewModels/MainViewModel.cs.StartAsync`:
  - сбрасывает `Status`/`StatusMessage` всех существующих записей (кроме `no_site`);
  - на `RowsLoaded` отписывает старые `Records`, чистит коллекцию, добавляет
    новые `r` (с `r.PropertyChanged += Record_PropertyChanged`), и зовёт
    `EnsureEmptyRows()`;
  - на `RowStatusChanged` со `status == "active"` обновляет
    `[ObservableProperty] PhoneRecord? ActiveRecord`.
- В `Views/TableTab.xaml.cs` слушает `MainViewModel.PropertyChanged` →
  при изменении `ActiveRecord` зовёт `Grid.ScrollIntoView(rec)`.

### 3.2 Подсветка ячеек, а не строк (важно!)

**Проблема**: WPF-UI (`<ui:ControlsDictionary/>` в App.xaml) подменяет
`ControlTemplate` у `DataGridRow`. `DataTrigger` с `Setter Property="Background"`
на `DataGridRow` через их шаблон **не пробивается** — Background задан
жёстко через TemplateBinding на BackgroundBrush.

**Решение** (в `Views/TableTab.xaml`): красим **каждую ячейку** через
собственный `Style TargetType="DataGridCell"` со своим `ControlTemplate`
(Border вокруг ContentPresenter) и `DataTrigger`-ами на `Status`. Визуально
строка выглядит полностью окрашенной, потому что её ячейки закрашены одинаково.

Цвета:
| Status   | Hex       | Что значит |
|----------|-----------|------------|
| `active` | `#3a3a00` | сейчас обрабатывается (жёлтый) |
| `ok`     | `#1a3a1a` | создан (зелёный) |
| `err`    | `#3a1a1a` | ошибка (красный) |
| `dup`    | `#3a1a2a` | дубль (розовый) |
| `skip`   | `#3a1a2a` | пропущен (розовый) |
| `no_site`| `#1a2a3a` | нет источника (синий) |

Если в будущем понадобится трогать стили DataGrid — **никогда не задавай
Background через RowStyle**, всегда через CellStyle (или ставь
`<Style TargetType="DataGridRow" BasedOn="{StaticResource {x:Type DataGridRow}}">`
и переопределяй Template).

### 3.3 Умный автоскролл логов + плавающая кнопка «вниз» (как в Telegram)

В `Views/MainTab.xaml` лог обёрнут в `<Grid>` поверх `RichTextBox` положена
круглая кнопка `▼` (`Ellipse` с `DropShadowEffect`).

В `Views/MainTab.xaml.cs`:
- при `Loaded` через `VisualTreeHelper` достаём `ScrollViewer` из шаблона
  RichTextBox;
- подписываемся на `ScrollChanged`:
  - `ExtentHeightChange > 0` (новый лог) + `_logAutoScroll == true` →
    `ScrollToEnd()`;
  - `VerticalChange != 0` (юзер сам крутит) → пересчитываем `_logAutoScroll`
    как `atBottom = VerticalOffset >= ScrollableHeight - 4`;
- кнопка видна когда `_logAutoScroll == false`;
- клик → `ScrollToEnd()` + сброс `_logAutoScroll = true`.

---

## 4. Архитектурные нюансы (чтобы не наступить)

### 4.1 BotRunner и UI — два набора PhoneRecord

В `BotRunner.RunSeleniumAsync`/`RunApiAsync` **локальная** переменная
`workRecs: List<PhoneRecord>`. Источник:
- если `opts.UseManualTable` — копируется из `opts.Records` (строки, что
  пользователь ввёл руками во вкладке Таблица);
- иначе — загружается через `App.Sheets.LoadPhonesAsync(...)` (новые экземпляры).

UI знает только про `MainViewModel.Records`. Чтобы **визуальные** статусы
работали — `BotRunner` обязан вызвать `cb.RowsLoaded?.Invoke(workRecs)` после
загрузки Sheets, чтобы UI заменил `Records` на эти же экземпляры. Не ломай
этот контракт.

### 4.2 Логи

`Services/LogService.cs` — событие `EntryAdded`. `MainViewModel.OnLogEntry`
делает `Application.Current.Dispatcher.BeginInvoke(...)` и пушит `Paragraph`
в `LogDocument` (FlowDocument). `MainTab.OnDataContextChanged` присваивает
`LogBox.Document = vm.LogDocument`.

`LogLevel`: `Info`, `Dim`, `Warn`, `Ok`, `Err`, `Bold`. Цвета берутся из
ResourceDictionary (`AccentBrush`, `RedBrush`, `YellowBrush`, ...).

### 4.3 Тёмная тема

`<ui:ThemesDictionary Theme="Dark"/>` — фиксированно тёмная. Все цвета через
`{DynamicResource Bg2Brush}` и т.п. Локальные кисти переопределяются в
`Themes/DefaultBrushes.xaml` (их подменяет `ThemeService.Apply` через
`Application.Current.Resources` для смены акцентов).

### 4.4 Selenium vs API

В `MainViewModel.StartAsync`:
```csharp
if (UseApiMode)
    await Task.Run(() => App.Bot.RunApiAsync(opts, callbacks));
else
    await Task.Run(() => App.Bot.RunSeleniumAsync(opts, callbacks));
```
`UseApiMode` — выбирается через комбобокс «🚀 API режим» в `SiteNames`.
`UseQuickUrl` — «⚡ Быстрый вход» (Selenium с готовой session-ссылкой).

API эндпоинт по умолчанию: `prostats.info` (см. `Services/ProstatsApi.cs`).
Если у юзера сетевой таймаут на `prostats.info:443` — **это не баг бота**,
проблема в провайдере / антивирусе / DNS.

---

## 4.5 Как добавить новый сайт (CRM) в дропдаун «Платформа»

Список платформ живёт **в одном месте** — `Resources/Constants.cs` → `Constants.Sites`.
Больше нигде сайты не захардкожены: `MainViewModel` строит `SiteNames` из ключей
словаря, Selenium ходит по `{siteUrl}/login` и `{siteUrl}/admin/visit/rt`,
а API-режим про сайты вообще не знает.

Чтобы добавить сайт — одна строка:
```csharp
{ "LeadFixer",     "http://crm.lead-fixer.ru" },
```

Перед добавлением обязательно проверить две вещи:
1. **Схема http/https.** Не у всех CRM валидный сертификат. Проверка:
   `curl -I https://crm.НОВЫЙ.ru/login` — если `SEC_E_WRONG_PRINCIPAL` /
   `certificate verify failed`, ставим `http://` (так уже сделано для
   `DSLeadsPlus`, `LeadSatellite`, `LeadFixer`).
2. **Форма логина та же.** Все эти CRM — Yii, и `SeleniumService.Login` ищет
   `By.Name("LoginForm[username]")` / `LoginForm[password]`. Проверка:
   `curl -s http://crm.НОВЫЙ.ru/login | grep -o "LoginForm\[[a-z]*\]"`.
   Если полей нет — понадобится отдельная ветка логина.

**Добавлено 2026-08-21:** `LeadFixer` → `http://crm.lead-fixer.ru`
(https не проходит — сертификат выписан не на этот хост; форма логина стандартная Yii).

---

## 4.6 API-режим: параллельность и живучесть (переделано 2026-08-21)

Раньше API-режим шёл строго последовательно с `Task.Delay(500)` после каждого
запроса, а таймаут молча считался УСПЕХОМ (`if (timedOut) return (true, ...)`).
Из-за этого статистика врала, а при падении prostats прогон превращался в
сплошные ошибки. Теперь так:

### Кто за что отвечает

| Файл | Роль |
|------|------|
| `Models/ApiJob.cs` | одна единица работы: телефон × оператор. Плоский список строится ДО старта |
| `Models/ResilienceOptions.cs` | настройки живучести (секция `api_*` в bot_config.json) |
| `Models/Api/ApiCallResult.cs` | классификация ответа: Success / Rejected / Retryable / Unknown / Fatal |
| `Services/IProjectApi.cs` | контракт API — чтобы движок можно было гонять на симуляторе |
| `Services/ApiThrottle.cs` | слоты параллельности, общий ритм, адаптивная пауза, предохранитель |
| `Services/ApiBatchRunner.cs` | воркеры, повторы с backoff, обработка Пауза/Стоп |
| `Services/RunJournal.cs` | журнал на диск (JSONL) + продолжение прерванного прогона |
| `Services/FlakyApiSimulator.cs` | поддельный «больной» prostats для самопроверки |
| `Services/ApiSelfTest.cs` | сценарии самопроверки |

### Ключевые правила — НЕ ЛОМАТЬ

1. **Таймаут ≠ успех и ≠ ошибка.** Это `Unknown`. Повторять его сразу НЕЛЬЗЯ —
   запрос мог дойти, получится дубль. Разбирается фазой сверки: если проект
   нашёлся на сервере — засчитываем, если нет — уходит в добивку.
2. **Фаза 4 (финал) выполняется ВСЕГДА** — из `finally`, и при Стопе, и при
   исключении. До переделки при Стопе терялись и история, и раскраска таблицы.
3. **Сверка ходит по своему CancellationToken** (`verifyCts`, 90 с), а не по `ct` —
   иначе после Стопа она бы мгновенно отваливалась и «непонятные» так и остались
   бы неразобранными.
4. **Счётчики только через Interlocked**, детали — под локом. Воркеров несколько.
5. **Предохранитель не роняет прогон, а ставит его на паузу.** Задания остаются
   в очереди. Сдаётся только по `BreakerMaxWaitMin` (по умолчанию 30 мин), и тогда
   всё равно идёт в фазу 4.
6. **Раскраска Sheets — одним `ColorCellsAsync` с await.** Никаких `_ = ColorCellAsync(...)`:
   так половина запросов не долетала при закрытии приложения.

### Самопроверка (обязательно после правок движка)

```powershell
LeadStoreAutoBot.exe --selftest-api           # корректность на падающем сервисе
LeadStoreAutoBot.exe --selftest-api stop      # Стоп посреди прогона
LeadStoreAutoBot.exe --selftest-api legacy    # замер: старое поведение
LeadStoreAutoBot.exe --selftest-api fast      # замер: новое поведение
LeadStoreAutoBot.exe --selftest-api healthy-legacy
LeadStoreAutoBot.exe --selftest-api healthy-fast
```
Отчёт — `api_selftest.txt` рядом с exe. Проверяются три инварианты:
придуманных = 0, потерянных = 0, дублей = 0.

Замеры на 120 заданиях (2026-08-21):

| Сценарий | Старое | Новое | Выигрыш |
|----------|--------|-------|---------|
| Сервис здоров | 95,7 c | 19,6 c | **4,9×** |
| Сервис падает (таймауты, 502, окна недоступности) | 215,8 c | 102,4 c | **2,1×** |

На падающем сервисе выигрыш меньше — и это правильно: предохранитель
намеренно стоит и ждёт, пока сервис оживёт, вместо того чтобы жечь задания.

---

## 4.7 Визуальный режим: CRM «Версия 2» + профили скорости (2026-08-21)

### Что случилось

Визуальный режим перестал работать вообще: «no such element» на каждом проекте.
Причина не в таймингах — **CRM переехала на «Версию 2»**. Разобрано вживую на
crm.lead.store (владелец залогинился сам, доступы не передавались):

1. **Контент уехал в `<iframe id="visit-rt" src="/iframe/#/visit/rt">`.**
   Внешний документ почти пустой. Без `SwitchTo().Frame` страница для Selenium
   пуста — отсюда «кнопки нет» и «существующих проектов: 0».
2. **Element UI → PrimeVue.** `el-button`→`p-button`, `el-checkbox`→`p-checkbox-input`,
   `el-textarea__inner`→`p-textarea`, `el-select-dropdown__item`→`p-select-option`.
   Внутри фрейма 194 элемента `p-*` против 8 `el-*`.
3. **У полей нет `id` и `label[for]`.** Опознаём по тексту подписи:
   `.//span[normalize-space(text())='Тег']/following::input[1]`, всё **в пределах
   `div.p-dialog`** — иначе цепляется колонка «Тег» из таблицы за диалогом.
4. **Колонка «Название» стала пятой** (была третьей). Ищем по заголовку;
   жёсткий `nth-child(3)` молча возвращал «Статус отправки».
5. **Выпадашка источников рендерится в `body` фрейма**, а не внутрь диалога —
   искать `.p-select-option` надо на уровне документа. Варианты: Сайты, Звонки,
   СМС, Ретро сайты, Ретро звонки — сравнивать текст ТОЧНО, иначе «Сайты»
   поймает «Ретро сайты».
6. **Операторы теперь B1, B2, B3, B8** — никакого B4. B8 бот НЕ трогает:
   что с ним делать — вопрос бизнеса, а не кода.
7. **Появились поля «Период» (6:00–22:00) и «Разделять по проектам»** — бот их
   не трогает, оставляет как есть.

Проверено: все 9 сайтов из `Constants.Sites` отвечают «Версия 2», так что
поддерживать старую вёрстку параллельно не нужно.

### Профили скорости

`Models/SeleniumSpeed.cs` — три штуки, `safe` по умолчанию:

| Профиль | Factor | SmartWaits | ReusePage |
|---------|--------|-----------|-----------|
| `safe` «Бережно» | 1.0 | нет | нет |
| `fast` «Быстро» | 0.4 | да | нет |
| `max` «Максимум» | 0.15 | да | да |

`Await(condition, timeoutMs, fallbackMs, what)` — при `SmartWaits=false` просто
спит; иначе опрашивает условие каждые 40 мс. **Не дождался — пишет в лог, ЧТО
именно не дождался, досыпает и едет дальше.** Счётчик `WaitFallbacks` идёт в отчёт:
если он не ноль, значит какое-то ожидание подобрано неверно.

### Правила — НЕ ЛОМАТЬ

1. **Всё, что внутри фрейма, требует `EnterFrame()`**, а после — `LeaveFrame()`,
   иначе следующая навигация упадёт. В `max` фрейм намеренно не покидается между
   проектами.
2. **`ReusePage` пропускает перезагрузку только при трёх условиях сразу**: нужный
   URL, диалога НЕТ, кнопка видна. Без проверки на диалог зависшая после ошибки
   форма заполнялась бы повторно.
3. **Значения ставить через `SetValue`** — нативный сеттер + события input/change.
   Простое `el.value = x` модель Vue игнорирует, поле визуально заполнится, а
   сохранится пустым.
4. **Состояние галок читать через `GetDomProperty("checked")`**, не через класс.

### Стенд и самопроверка

`MockCrmServer` поднимает `TcpListener` (не `HttpListener` — тот требует
регистрации префикса и без админа падает) и отдаёт ДВЕ страницы: внешнюю
оболочку с `<iframe>` и внутреннее приложение на разметке PrimeVue. Обе на одном
origin, поэтому localStorage общий и снаружи видно, что сохранила форма внутри.

```powershell
LeadStoreAutoBot.exe --selftest-selenium           # замер трёх профилей
LeadStoreAutoBot.exe --selftest-selenium --show    # с видимым окном Chrome
LeadStoreAutoBot.exe --selftest-selenium --diag    # вёрстка снова сменилась
```

Тест проверяет ДВЕ вещи, и вторая появилась не сразу:
- профили заполняют форму одинаково;
- **в форму попали именно ожидаемые значения**. Без этой проверки тест один раз
  уже дал ложное «всё хорошо»: галки B2/B3 не вставали из-за бага в стенде, но
  ошибка была одинаковой во всех трёх профилях, и сравнение её не заметило.

Замеры 2026-08-21 (3 проекта на профиль, «задумчивость» стенда 400 мс):

| Профиль | Сек/проект | Ускорение | Откатов |
|---------|-----------|-----------|---------|
| Бережно | 10,3 | базовый | 0 |
| Быстро | 2,2 | **4,6×** | 0 |
| Максимум | 1,9 | **5,5×** | 0 |

Чего стенд НЕ проверяет: реальные задержки сети и живую вёрстку CRM. Первый
боевой прогон — на 2–3 строках.

### Ложные успехи: «диалог закрылся» ≠ «проект создан»

2026-08-21 бот отрапортовал «✅ создано 3», а в CRM было пусто. Признаком успеха
считался закрывшийся диалог — а он закрывается независимо от ответа сервера.

Разобрано перехватом запроса на живой странице (запрос блокировался, на сервер
ничего не уходило). Форма шлёт `POST /admin/visit/rt-project-save` с телом вида:

```json
{"tag":"21.08","name":"79000000001_сайт.рф_O","content":"79000000001",
 "limit":10,"type":"hosts","workdays":["1".."7"],
 "srcrt":true,"srcbl":true,"srcmt":true, ...}
```

Что выяснилось:
- тег, название и телефон **доходят** до модели через JS-сеттер + событие input;
- **лимит НЕ доходил**: `p-inputnumber` обновляет модель только по `blur`.
  В запрос уходило прежнее значение. Исправлено — `SetValue(..., alsoBlur: true)`;
- операторы маппятся в `srcrt` / `srcbl` / `srcmt`.

**Теперь бот читает ответ сервера.** `ArmSaveWatch()` вешает перехватчик на
fetch/XHR внутри фрейма перед сохранением, `VerifySaveResponse()` ждёт ответ и
бросает исключение, если HTTP ≥ 400 или в теле есть `error` / `success:false` /
«запрещено» / «ошибка». Ответ пишется в лог — по нему видно, почему CRM отказала.

Проверяется сценарием `--selftest-selenium --reject`: стенд отвечает отказом,
бот обязан упасть, а не отчитаться об успехе.

### Если вёрстка сменится опять

Кнопка ищется семью способами; если ни один не сработал, бот пишет в лог список
всех видимых кнопок и сохраняет `crm-dump-add-button-not-found-*.html/.png`
рядом с exe. По списку кнопок обычно сразу видно новый селектор.

---

## 5. Привычки пользователя (выявлено в практике)

- **Запускает бота через установщик** `LeadStoreAutoBot_Setup.exe`, а не
  напрямую из `bin/Release/.../publish/`. После любых правок надо
  пересобирать установщик, иначе он будет тестировать старую версию.
- Любит автоматизацию для **визуальной** обратной связи (подсветка строк,
  скролл к активной, кнопка-вниз). НЕ любит принудительное переключение
  вкладок — делать всё ненавязчиво.
- Часто отправляет логи приложения как доказательство — это удобно для
  отладки, ориентируйся на них.
- Общается на русском, можно отвечать так же.

---

## 6. Текущий BouncyCastle warning (не критично)

`Services/BouncyCastleRsa.cs(53,35): warning CS8604` — null-safety
предупреждение в `CreateDigest(string name)`. Не трогаем; оно не влияет
на работу. Если будем рефакторить — добавить `name ?? throw...` или
`?` в сигнатуру.

---

*Последнее обновление: 2026-08-21 — LeadFixer, параллельный API с предохранителем (§4.6),
ускорение визуального режима профилями (§4.7).*

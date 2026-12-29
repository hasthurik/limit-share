# Limit Share — Google Antigravity Plugin

[Русский](#русский) | [English](#english)

**Limit Share** is a lightweight, zero-dependency Windows UI plugin (MCP App) for **Google Antigravity** that displays live Google quota limits (**Gemini** and **Claude / GPT**, 5-hour and weekly windows) directly inside the app and lets 1 to 6+ people fairly split a shared subscription with automatic, conflict-free Private GitHub Gist synchronization.

**Limit Share** — лёгкий локальный UI-плагин (MCP App) для **Google Antigravity** на Windows без сторонних зависимостей. Он показывает живые квоты Google (**Gemini** и **Claude / GPT**, окна 5 часов и 7 дней) прямо внутри интерфейса и позволяет честно делить общую подписку на 1–6+ человек с автоматической синхронизацией через приватный GitHub Gist.

---

## Русский

### Зачем нужен этот плагин
Если вы пользуетесь Google Antigravity в одиночку, вам приходится вручную открывать меню квот, чтобы понять, сколько осталось от 5-часового и недельного лимита и какая модель расходует больше всего квоты.
Если вы **делите одну подписку** (семейный доступ или небольшая команда на 2–6 человек), проблема ещё острее: Google показывает только общий остаток на весь аккаунт, и непонятно, **кто именно сколько потратил** и не превысил ли свою долю (например, 50% на двоих или 33% на троих).

**Limit Share** решает обе задачи:
- показывает **точные живые квоты Google** прямо в боковой панели Antigravity (в том числе в компактном мини-режиме рядом с чатом);
- **честно разделяет расход между участниками** без двойного учёта, даже если все работают одновременно;
- не требует Node.js, Python, Google Drive, баз данных или сторонних серверов.

### Возможности
- **Чистый интерфейс (v2.0) с переключением языка RU / EN:**
  - **Главная:** личное кольцо вашей доли, живые остатки подписки Google (`Gemini Models` и `Claude & GPT Models`, 5ч + неделя), общая полоса расхода с вашей границей и компактный список участников.
  - **Аналитика:** объединённая круговая диаграмма расхода по всем моделям относительно **вашей выделенной доли** (с переключением окон `5 часов` / `Неделя` / `Месяц`) и график расхода по дням по всем участникам.
  - **Синхронизация:** мастер настройки приватного GitHub Gist в 2 клика, приглашение остальных участников по коду `JOIN:...` (аккаунт GitHub им не нужен), а также резервные варианты (общая папка или одноразовый код `FQ3`).
  - **Настройки:** количество участников (1–6+), равное деление или кастомная доля, день расчётного цикла, калибровка бюджета, путь к `agy` и прокси.
- **Компактный режим («Мини»):** сворачивает панель в узкую живую плашку с остатками Gemini, Claude/GPT и вашей доли, которую удобно держать открытой в правой панели рядом с чатом.
- **Высокая производительность:** нативный C# (`.NET Framework 4.x`), ~1 МБ на диске, ~45 МБ ОЗУ, ~40 мс отклик интерфейса, 0% CPU в простое.

### Как это работает под капотом
1. **Точные лимиты Google (`agy CLI`):** плагин опрашивает официальный `agy usage --json` (с кэшем на 60 секунд и фоновым обновлением, чтобы интерфейс не тормозил) и автоматически подхватывает системный прокси Windows, если он включён.
2. **Подсчёт личного вклада (QU):** плагин в режиме **только чтения** сканирует локальные транскрипты Antigravity (`transcript.jsonl`) за текущий месяц (пропуская старые файлы и кэшируя неизменённые) и переводит токены (input / cache read / output с весами моделей) в условные единицы квоты (**QU**).
3. **Распределение без двойного учёта:**
   - Каждый ПК знает свой локальный расход в QU (отдельно для Gemini и Claude/GPT, за 5ч / неделю / месяц).
   - Когда все участники синхронизированы, реальный расход подписки из Google (`100% - остаток`) делится **строго пропорционально** их QU — сумма всегда точно равна цифре Google.
   - Встроенная защита от устаревших данных: если второй ПК давно не выходил на связь, его несинхронизированный расход **не приписывается вам** — он отображается отдельно как *«Другие устройства»*.
4. **Синхронизация через приватный GitHub Gist:**
   - Каждый участник пишет **только свой файл** (`member_<id>.json`) внутри одного приватного Gist — конфликтов записи и перезатирания данных не бывает.
   - В JSON хранятся только агрегированные числа (имя, QU, статистика по дням) — **никакого текста чатов, кода или промптов**.
   - Сервер плагина раз в 3 минуты в фоне проверяет изменения (даже если вкладка Limit Share закрыта): чтение идёт с заголовком `ETag` (если ничего не изменилось — пустой ответ `304 Not Modified`), а отправка вашего файла выполняется **только если расход реально изменился**.
   - **Разделение ролей:** только **Хост** (создатель Gist) видит генерацию кода приглашения и кнопки удаления участников; при необходимости хост может в любой момент отозвать токен на GitHub.

### Установка (Windows)

**Способ 1 — одной командой в PowerShell (рекомендуется):**
```powershell
irm https://raw.githubusercontent.com/hasthurik/limit-share/main/install-remote.ps1 | iex
```
Скрипт скачает последнюю версию, остановит старый процесс плагина при обновлении, скопирует файлы в `%USERPROFILE%\.gemini\config\plugins\limit-share` и при необходимости установит официальный `agy` CLI.

**Способ 2 — вручную через ZIP:**
1. Нажмите **Code -> Download ZIP** на GitHub и распакуйте архив.
2. Запустите двойным кликом **`install.bat`** (или `install.ps1` в PowerShell).

**После установки:** перезапустите **Antigravity App** — **Limit Share** появится в левой боковой панели и в меню `+` правой панели.

### Быстрый старт и настройка на команду (2–6+ ПК)
- **Если вы один (1 ПК):** просто откройте Limit Share, перейдите в **Настройки** и выберите `1 (100%)`. Всё работает сразу без синхронизации.
- **Если вас несколько (2–6+ ПК):**
  1. **На ПК хоста (1-й ПК):** откройте вкладку **Синхронизация** -> нажмите **«Открыть страницу токена GitHub»** (откроется страница с уже выбранным минимальным правом `gist`) -> создайте и скопируйте токен -> вставьте его в плагин и нажмите **«Создать приватный Gist»**.
  2. Скопируйте появившийся код приглашения `JOIN:...` и отправьте участникам в личные сообщения.
  3. **На ПК остальных участников (аккаунт GitHub не нужен):** установите плагин -> откройте вкладку **Синхронизация** -> вставьте код `JOIN:...`, введите своё имя и нажмите **«Подключиться»**.

### Конфиденциальность и хранение данных
- Все локальные данные плагина хранятся в `%USERPROFILE%\.gemini\antigravity\plugin_data\limit-share` в 5 небольших JSON-файлах общим объёмом **~3 КБ** (файлы перезаписываются поверх и не засоряют диск).
- Токен GitHub хранится только локально на вашем ПК и маскируется в интерфейсе (`••••••••`). В открытом доступе ничего не публикуется: создаётся **приватный** (`secret`) Gist.

---

## English

### Why this plugin exists
When using Google Antigravity solo, checking your 5-hour/weekly quota and seeing which models consume the most budget requires opening separate menus and guessing.
When **sharing one subscription** across a family or small team (2–6+ people), Google only shows the combined account-wide remaining quota — making it impossible to tell **who spent what** and whether you are staying within your fair share (e.g., 50% each for 2 people, or 33% for 3).

**Limit Share** solves both problems:
- displays **exact live Google quotas** right inside Antigravity (including a compact mini-strip pinned beside your chat);
- **fairly splits consumption across members** with zero double-counting, even during simultaneous work;
- requires no Node.js, Python, Google Drive, databases, or third-party servers.

### Features
- **Clean v2.0 UI with live RU / EN switcher:**
  - **Overview:** personal share donut ring, live Google subscription remaining quotas (`Gemini Models` and `Claude & GPT Models`, 5h + weekly), shared split bar with your personal boundary marker, and compact per-member rows.
  - **Analytics:** unified per-model donut chart measured relative to **your allocated share** (switchable between `5h` / `Week` / `Month`) and a multi-member daily usage bar chart.
  - **Sync:** 2-click Private GitHub Gist setup wizard, 1-click `JOIN:...` invite code for teammates (no GitHub account required for joining members), plus fallback shared-folder and `FQ3` snapshot code modes.
  - **Settings:** member count presets (1–6+), equal or custom share split, billing cycle day, manual/auto calibration, `agy` path, and proxy override.
- **Compact Mini-Strip Mode:** click **Mini** in the header to collapse the dashboard into a slim live widget beside your chat.
- **Lightweight & Fast:** native Windows C# (`.NET Framework 4.x`), ~1 MB on disk, ~45 MB RAM, ~40 ms UI response time, 0% idle CPU.

### How it works under the hood
1. **Exact Google Quotas (`agy CLI`):** queries the official `agy usage --json` CLI (with a 60s stale-while-revalidate disk cache so UI clicks stay instant) and automatically inherits Windows System Proxy settings when enabled.
2. **Local Contribution Scoring (QU):** reads Antigravity's local `transcript.jsonl` files in **read-only mode** for the current billing cycle (skipping older months and caching unchanged files) and converts weighted input / cache-read / output tokens into Quota Units (**QU**).
3. **Zero-Double-Counting Attribution:**
   - Each PC tracks its own local QU separately for Gemini and Claude/GPT across 5-hour, weekly, and monthly windows.
   - When peers are synced, Google's exact account consumption (`100% - remaining`) is split **proportionally** by each member's QU so the total always matches Google's live number.
   - Built-in stale-peer protection: if another PC has not synced recently, its unexplained usage is **never blamed on you** — it is isolated as *Other devices*.
4. **Private GitHub Gist Sync:**
   - Each member writes **only their own file** (`member_<id>.json`) inside a single secret Gist — zero merge conflicts or overwrites.
   - Only aggregate numeric stats (member name, QU totals, daily totals) are synced — **never chat text, prompts, or source code**.
   - A 3-minute background sync timer keeps your file up to date even when the Limit Share tab is closed, using HTTP `ETag` (`304 Not Modified` on no changes) and dirty-checked writes (uploads only when your usage actually changes).
   - **Host vs. Member roles:** only the **Host** (Gist creator) can generate invite codes or remove members, and can revoke the GitHub token at any time.

### Installation (Windows)

**Option 1 — one-line PowerShell install (recommended):**
```powershell
irm https://raw.githubusercontent.com/hasthurik/limit-share/main/install-remote.ps1 | iex
```
The script downloads the latest release, stops any running `limit-share-server` process during updates, installs the plugin to `%USERPROFILE%\.gemini\config\plugins\limit-share`, and installs the official `agy` CLI if needed.

**Option 2 — manual ZIP install:**
1. Click **Code -> Download ZIP** and extract the archive.
2. Double-click **`install.bat`** (or run `install.ps1` in PowerShell).

**After installation:** restart **Antigravity App** — **Limit Share** will appear in the left sidebar and in the side pane `+` menu.

### Quick Start & Team Setup (2–6+ PCs)
- **Solo (1 PC):** open Limit Share, go to **Settings**, and pick `1 (100%)`. Works immediately with no sync needed.
- **Shared Subscription (2–6+ PCs):**
  1. **Host (PC #1):** open the **Sync** tab -> click **Open GitHub Token Page** (pre-selects only the minimal `gist` scope) -> generate and copy the token -> paste it into Limit Share and click **Create Private Gist**.
  2. Copy the generated `JOIN:...` invite code and send it privately to your teammates/family.
  3. **Other members (PC #2–6, no GitHub account needed):** install the plugin -> open the **Sync** tab -> paste the `JOIN:...` code, enter your name, and click **Join Family**.

### Privacy & Storage
- Local plugin state is stored in `%USERPROFILE%\.gemini\antigravity\plugin_data\limit-share` across 5 tiny JSON files totaling **~3 KB** (overwritten in place; no unbounded log growth).
- Your GitHub token is stored locally only and masked in the UI (`••••••••`). Sync uses a **secret (private)** Gist.

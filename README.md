# Limit Share — Google Antigravity Plugin

[Русский](#русский) | [English](#english)

---

## Русский

### Для чего этот плагин
**Limit Share** — локальный UI-плагин (MCP App, интерфейс RU / EN) для Google Antigravity на Windows. Он нужен тем, кто хочет:
- видеть **точные живые лимиты Google** (отдельно **Gemini** и **Claude / GPT**, окна 5 часов и 7 дней) прямо внутри Antigravity;
- **честно делить семейную или командную подписку** на 2–6+ человек (50/50, 33/33/33, 25/25/25/25 или кастомные доли) без двойного учёта при одновременной работе;
- отслеживать расход по каждой модели на круговой диаграмме относительно своего выделенного лимита (за 5 часов, неделю или месяц) и держать компактную мини-плашку рядом с чатом.

Не требует Node.js, Python, Google Drive или сторонних серверов.

### Как установить (Windows)
**Способ 1 — одной командой в PowerShell:**
```powershell
irm https://raw.githubusercontent.com/hasthurik/limit-share/main/install-remote.ps1 | iex
```
Скрипт сам установит плагин в `%USERPROFILE%\.gemini\config\plugins\limit-share` и при необходимости поставит официальный `agy` CLI для точных данных Google.

**Способ 2 — двойным кликом:**
Нажмите **Code -> Download ZIP**, распакуйте архив и запустите **`install.bat`**.

После установки **перезапустите Antigravity App** — в левом меню и в `+` правой боковой панели появится **Limit Share**.

### Как пользоваться
- **Автономно (1 ПК):** работает сразу после установки. Выберите `1 (100%)` или нужное число участников — плагин автоматически покажет живые квоты Google и ваш расход по моделям.
- **Компактный режим:** нажмите **«Мини»** в шапке плагина, чтобы свернуть его в узкую плашку и держать открытой в правой панели рядом с чатом.
- **Синхронизация на 2–6+ ПК (через приватный GitHub Gist):**
  1. **Хост (1-й ПК):** откройте вкладку **«Синхронизация (GitHub Gist)»** -> нажмите **«Открыть страницу токена GitHub»** (уже выбрана только галочка `gist`) -> скопируйте токен -> нажмите **«Создать семейный Gist»** -> скопируйте код приглашения `JOIN:...` и отправьте участникам в личку.
  2. **Остальные участники (2–6-й ПК, аккаунт GitHub не нужен):** откройте вкладку **«Синхронизация»** -> вставьте код `JOIN:...`, введите своё имя и нажмите **«Подключиться»**.
  3. **Управление:** только у хоста есть кнопки удаления участников и генерация приглашений; в любой момент хост может отозвать токен на GitHub.

---

## English

### What this plugin does
**Limit Share** is a local UI plugin (MCP App, RU / EN interface) for Google Antigravity on Windows. It helps you:
- monitor **exact live Google quotas** (**Gemini** and **Claude / GPT** separately, 5-hour and weekly windows) directly inside Antigravity;
- **fairly split a shared family or team subscription** across 2–6+ members (50/50, 33/33/33, 25/25/25/25, or custom shares) with zero double-counting during simultaneous use;
- track per-model consumption on a donut chart relative to your allocated quota (5-hour, weekly, or monthly) and keep a compact mini-strip pinned beside your chat.

Requires no Node.js, Python, Google Drive, or external servers.

### How to install (Windows)
**Option 1 — one-line PowerShell install:**
```powershell
irm https://raw.githubusercontent.com/hasthurik/limit-share/main/install-remote.ps1 | iex
```
The script automatically installs the plugin to `%USERPROFILE%\.gemini\config\plugins\limit-share` and installs the official `agy` CLI if needed for exact Google quota data.

**Option 2 — double-click install:**
Click **Code -> Download ZIP**, extract the archive, and double-click **`install.bat`**.

After installation, **restart Antigravity App** — **Limit Share** will appear in the left sidebar and in the side pane `+` menu.

### How to use
- **Standalone (1 PC):** works immediately after installation. Pick `1 (100%)` or your group size — the plugin displays live Google quotas and your per-model breakdown automatically.
- **Compact mode:** click **Mini** in the plugin header to collapse it into a narrow live strip you can keep open in the right side pane next to your chat.
- **Sync across 2–6+ PCs (via private GitHub Gist):**
  1. **Host (PC #1):** open the **Sync (GitHub Gist)** tab -> click **Open GitHub Token Page** (`gist` scope is pre-selected) -> copy the token -> click **Create Private Family Gist** -> copy the `JOIN:...` invite code and send it privately to members.
  2. **Other members (PC #2–6, no GitHub account required):** open the **Sync** tab -> paste the `JOIN:...` code, enter your name, and click **Join Family**.
  3. **Management:** only the host sees invite generation and member removal controls, and can revoke the token on GitHub at any time.

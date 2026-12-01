using AgentVirtualHand.Assist.Safety;
using AgentVirtualHand.Server;

namespace AgentVirtualHand.Assist.Desktop;

/// <summary>Sekcja /api/help o pulpicie - doklejana tylko w avh-assist.</summary>
internal static class DesktopHelp
{
    private static string Consent => AssistEdition.IsSafe
        ? "The person at the computer turns on \"Allow screen view\" (read) in their window; without it you get " +
          "`403` with a hint - ask them. This is **avh-assist-safe**: mouse and keyboard control does not exist " +
          "here, so `/api/ui/act` and `/api/ui/run` always return `403` - tell the person what to click instead."
        : "The person at the computer turns this on in their window: \"Allow screen view\" (read) and " +
          "\"Allow mouse & keyboard control\" (act). Without it you get `403` with a hint - ask them.";

    public static string Markdown() => $$"""

        ## Screen and UI (avh-assist on Windows)
        {{Consent}}
        `GET /api/screen/status` tells what is allowed. Everything you do here shows in their window.

        Work in this order - text first, pixels last:
        1. `GET /api/ui/windows` - top-level windows (title, process, hwnd, bounds, foreground).
        2. `GET /api/ui/snapshot?window=<title part>` - compact text list of the window's controls:
           `[17] Button "Save" #saveBtn @640,410 80x24`. The number in `[]` is a **ref** for actions.
           Optional: `process=`, `hwnd=`, `max=300`, `depth=30`, `all=true` (include hidden/structural),
           `format=json`. Without a window selector it reads the foreground window.
        3. `POST /api/ui/act` - one action (JSON below). Returns `target`, `foreground`, `newWindows`.
        4. `POST /api/ui/run {"steps":[ ...acts... ]}` - several actions in one call; stops at the first
           error (`failedStep`, `error`). The whole run must fit in {{ExecLimits.MaxSyncExecSeconds}} s.
        5. `GET /api/screen/shot` - JPEG of the screen; save it and look at it when text is not enough.
           `marks=true` draws numbered boxes on controls of the target window - the numbers are refs.
           Where: `window=` / `process=` / `hwnd=` (one window), `monitor=0|1|all`, `region=x,y,w,h`;
           default is the monitor with the foreground window. `maxSide=1600`, `format=png`, `quality=75`.
           `GET /api/screen/last` - geometry and mark list of your last shot. `GET /api/screen/monitors`.
        6. `GET /api/screen/text` - the screen as a character grid with the screen's proportions (OCR + UI
           Automation, ~1 s): text where it is on screen, frames `- | +`, controls `[ OK ]`, `[x]`, `[field  ]`,
           graphics `:`, then a list of clickable controls with exact screen pixels. Cheaper than a shot when
           you need the layout. Same `window=` / `process=` / `hwnd=` / `monitor=` / `region=` as the shot;
           `cols=` (default: from the font size), `compact=true` (no frame/ruler), `controls=false`.
           Entry numbers label the current list. Click a listed control with its `x,y` and `"space":"screen"`.
           Click a grid cell with `{"x": <col>, "y": <row>, "space": "text", "action": "click"}` - cells with
           text snap to the exact word, so `x`/`y` from the ruler and row numbers are enough.
        7. `GET /api/ui/ocr?window=...` - text recognised on screen with boxes (slow, 1-3 s; for apps
           whose snapshot is empty: games, remote desktops, some Java/Electron apps).

        Action body - pick ONE target, then `action` and optional `value` / `wait`:
        ```json
        { "ref": 17, "action": "invoke" }
        { "window": "Setup", "type": "Button", "name": "Next", "action": "invoke", "wait": 10 }
        { "window": "*Notepad", "type": "Edit", "action": "setValue", "value": "hello" }
        { "text": "Accept all", "action": "click" }
        { "x": 412, "y": 230, "action": "click" }
        { "window": "Notepad", "action": "activate" }
        { "action": "keys", "value": "ctrl+s" }
        ```
        Targets: `ref` | control selector (`window`/`process`/`hwnd` + `name`, `type`, `automationId`,
        `index`) | `text` (found by OCR) | `x`+`y` (pixels of YOUR LAST SCREENSHOT; add `"space":"screen"`
        for real screen pixels, `"space":"text"` for a cell of your last screen text) | only a window selector | nothing (keyboard goes to the focused window).
        `name` and `window` match a part of the text, or a mask with `*`/`?`; case-insensitive.
        `type`: Button, Edit, CheckBox, RadioButton, ComboBox, List, ListItem, MenuItem, TabItem,
        TreeItem, Hyperlink, DataItem, Document, Text, Window, ...
        Actions: `invoke` (press via UI Automation - most reliable), `click`, `doubleClick`, `rightClick`,
        `hover`, `focus`, `setValue` (value), `typeText` (value; `\n` = Enter), `keys` (value, chords
        separated by spaces: `"ctrl+a delete"`, `"alt+f4"`, `"win+r"`, `"enter"`), `toggle`, `expand`,
        `collapse`, `select`, `scroll` (value = notches, negative = up), `activate`, `minimize`,
        `maximize`, `restore`, `close`, `sleep` (value = ms).
        `wait` (seconds) retries until the target appears - use it instead of sleeping and polling.

        Limits: windows of programs running as administrator, UAC prompts and the lock screen do not
        accept input from avh-assist (`409` says so) - ask the person to handle those. Refs expire after
        a few thousand newer ones and break when the window is rebuilt (`404`/`410`): take a new snapshot.
        After each action check `newWindows`/`foreground` or take a new snapshot before the next step.

        """;
}

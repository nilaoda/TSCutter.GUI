# Remote editing

Start remote editing from the desktop settings, or run TSCutter.GUI from the command line without a desktop environment. Other devices connect to the host in a browser to open media, mark cuts and export clips. In account mode, each account has its own editing process and can access only its assigned folders.

## Start and sign in from the desktop

1. On the host, open **Tools → Remote Editing**. Select existing default open and save folders. They can be the same or contain one another.
2. Add usernames and passwords under **User accounts**. Each account can use the global default folders or have its own.
3. Start the service, copy an access link, and give it to the user along with their account credentials. Users open the link in a browser and sign in. Each account allows one controlling browser at a time. When another browser is already connected, for example a page left open elsewhere or one whose network dropped, **Continue here** disconnects it and moves the workspace to this browser with its editing state; the other page shows that the workspace is in use elsewhere.

**Allow access from this local network** is on by default; turn it off to accept connections only from this computer. The host's local editor is locked while the service runs. Closing the remote settings window keeps the service running; **Stop remote editing**, or confirming that you want to close the host, stops all its workspaces.

## Folders and accounts

Under **User accounts**, clear **Use global default** for **Default open folder** or **Default save folder**, choose a location, and save.

- Accounts can access only these two folders and their subfolders, and can open and save files anywhere within them.
- Accounts sharing a folder can modify its files. For independent access, assign folders that neither overlap nor contain one another.
- Open, save and folder dialogs switch between the media and output folders; when both are the same, only **Workspace folder** is shown. Repaired or exported files can be reopened to continue editing, and projects in either folder save updates directly.
- Manual saves ask before replacing an existing file. Media exports delete the old file after validation and before writing, so a failed export cannot restore it; projects, cut points, reports and images are written to a temporary file first. Automatically generated outputs choose another name or report a conflict instead of silently overwriting.
- Select an existing file in the save dialog to reuse and edit its name; **New folder** creates a subfolder in the current location.
- The file dialogs list file names, sizes and modified dates. Select a column header to sort by it and select it again to reverse the order; folders stay first, and numbers in names sort by value (2 before 10). The order is kept while the workspace runs. Drag a header edge to resize a column. Narrow screens show only the date, with the full time in a tooltip.
- Remote workspaces support media files and projects; open disc sources in the desktop app.

Changing a running workspace's folders requires confirmation and discards its unsaved edits. Only that account's workspace is stopped, and its browser can reconnect with the same login. Finish exports or media loading and close workspace dialogs before applying a folder change.

Default folders, connection settings, accounts and account preferences are saved in `TSCutter.GUI/remote-editing.json` under the application data folder, with passwords stored as salted hashes. Closing the settings window saves the default folders even before the service starts; use the save button to apply per-account folder changes.

## Workspaces and sign-in

Each account has its own editing process, state and preferences. The browser cannot close the main editor window or exit the app; child dialogs close normally, and administrators stop workspaces.

- Disconnecting or signing out keeps the workspace. Resetting a password revokes that account's logins and disconnects its browser, and also keeps the workspace.
- Stopping a workspace, disabling or deleting its account, stopping the service or exiting the host discards unsaved edits and remote saved-frame templates. Saved projects and exported files stay on disk.
- Workspaces start on demand, with up to four retained processes by default; the limit can be changed before starting the service. Empty disconnected workspaces are reclaimed after 30 minutes. Workspaces with loaded media, clips, queued exports or open dialogs are kept until stopped. Stop unused workspaces to free capacity.

The same browser can reconnect from a bookmark while the host stays open, the access address is unchanged and its login is still valid. Stopping and restarting the service also keeps logins when the default open and save folders and the access address are unchanged. Restarting the host requires signing in again.

## Browser controls

Use **Open** to select media. Mark cuts and save clips as in the desktop app; results default to the account's default save folder, and the save dialog can select either assigned folder.

The floating controls panel has **Picture**, **Input** and **Connection** tabs. It opens from the bottom on phones and floats at the bottom-right on desktop; closing it leaves a small button on the right edge, which can be dragged up or down so it does not cover content; the browser remembers its position. Clicking outside or pressing Esc closes the panel without clicking the editor underneath. Enable sound or show the phone keyboard in **Input**; audio is transmitted only while sound is on.

Text copied in the editor is written to this device's clipboard. When the browser does not allow that automatically, a prompt appears at the top of the page; click **Copy to this device** to finish. Copied images are shown in the prompt, where they can be copied with a right-click or long-press, or downloaded; for large images the prompt shows preparation and transfer progress, and the transfer can be cancelled at any time. Pressing <kbd>Ctrl</kbd>+<kbd>V</kbd> or using the browser's paste menu in an editor text box pastes text from this device's clipboard. All of this also works over plain HTTP on a local network. Editor shortcuts accept both <kbd>Ctrl</kbd> and <kbd>⌘</kbd>, so they also work on a Mac with the two keys swapped.

**Quality** defaults to **Sharp** and **Resolution** to automatic, which follows the device's pixel density within the quality preset's size limit. If text looks blurred, try Sharp or choose a higher resolution.

- 720p, 1080p, 1440p and 4K set output pixel limits while keeping the workspace aspect ratio. With a fixed resolution, Quality controls encoding quality and bitrate rather than output size. The maximum is 3840 × 2160, or 2160 × 3840 in portrait.
- **Aspect ratio** defaults to **Follow screen**; choose 16:9 for a widescreen workspace. Interface scaling follows the device's display density and browser zoom.
- Lower the resolution to reduce the host's encoding load, or lower the quality to reduce bandwidth.

Phones start in **Touchpad mode**:

- Slide one finger to move the cursor, tap to left-click, tap with two fingers to right-click, and slide two fingers in parallel to scroll. Hold one finger, then slide to drag.
- The virtual cursor and the desktop mouse cursor show text, link and resize shapes; draggable areas show a hold-to-drag hint in the upper-left corner.
- Pinch to zoom, and use **Fit picture to window** to restore the full picture.
- Touching the workspace does not open the keyboard; choose **Show keyboard** in the **Input** tab when you need to type.
- With Touchpad mode off, touch works directly, and sliding one finger pans a zoomed picture.

## Video and network

Video is sent over WebSocket using software-encoded H.264 by default, at up to 60 fps. In the **Picture** tab you can switch to AV1, optimized for screen content, or to JPEG images. The selected mode must be supported by both the host and the browser; actual frame rate and clarity depend on resolution, host performance, browser and network.

- H.264 adjusts bitrate and capture rate from playback feedback; congestion does not change the selected video mode or resolution.
- In H.264 and AV1 modes, capture pauses while the page is hidden and the picture refreshes when you return.
- After a recoverable playback or delivery error, the browser keeps the last picture and retries the selected video stream up to three times in a row; the workspace and edits stay intact. If playback cannot recover, the **Connection** tab shows the reason. Choose **Retry selected video mode** or pick another mode.

The service uses HTTP. Allow inbound TCP traffic on the web port for other devices to connect. IPv4 is used by default. To add IPv6, allow LAN access and select **Enable IPv6 listening** (off by default); both address families then share the same port, and the address list includes available IPv6 addresses. IPv6 URLs need square brackets, for example `http://[2001:db8::1]:5360/`.

::: tip Process media in scripts
`TSCutterGUI --web-ui` starts the browser-based editor described here. To inspect, cut or repair files directly in scripts, use the standalone [`tscutter` command-line tool](./cli).
:::

## AI assistants (MCP)

In account mode, the service also offers the tools of [`tscutter mcp`](./cli#use-with-ai-assistants-mcp) at `/mcp` on the same address, so an AI assistant on another computer can view frames, write clip point files and projects, and export them in an account's folders. Under **User accounts**, select the account, choose **New token…** and give the token a name to tell it apart; **MCP → Remote Editing Account Tokens…** in the main menu opens the same page. The token is shown once, together with the address and a client configuration example; only its digest is saved, so it cannot be viewed again, and an account can have up to eight tokens. One token can be set up in several assistants; create a separate token for an assistant you may want to disconnect on its own. For example, in Claude Code:

```sh
claude mcp add --transport http tscutter http://192.168.1.10:5360/mcp --header "Authorization: Bearer <token>"
```

- The tools can only read and write the account's two folders. Paths outside them are refused, and clip point files and projects must refer to sources inside them too; `list_files` without a folder lists the two folders, so the assistant can find the recordings.
- **Revoke** disconnects every client that uses the token; disabling or deleting the account stops all of its tokens. Running and waiting calls stop as well, and an export stopped this way leaves no partial file; changing the account's folders stops its running calls in the same way.
- Each account runs one tool call at a time, and further calls wait while sending progress notifications; all accounts together run at most as many calls as the worker process limit. Tool calls run in their own processes, so the browser can be used at the same time.
- Wrong tokens count towards the same limit as failed sign-ins. The token travels in plain text over HTTP; put the service behind an HTTPS reverse proxy if it can be reached from the internet.
- The single-user service with a pairing code has no accounts, so its `/mcp` accepts no token and its Web UI has no **MCP** menu.

Signed-in users can also manage their own tokens under **MCP → My MCP Tokens…** in the Web UI: the window shows the `/mcp` address as the browser reaches the service, lists the account's tokens, and creates or revokes them. A token created there works like one created by the administrator and can only use the account's folders. **Let accounts create their own MCP tokens in the Web UI** under **Connection**, on by default, turns this off without affecting existing tokens.

A headless account service manages tokens with `--web-user`, and a running service applies them like other account changes:

```sh
TSCutterGUI --web-user token-add alice claude-code
TSCutterGUI --web-user token-list alice
TSCutterGUI --web-user token-revoke alice claude-code
TSCutterGUI --web-user mcp-self-service off
```

`mcp-self-service on|off` decides whether accounts can manage their own tokens in the Web UI.

When the assistant runs on the same computer as TSCutter, the desktop app's [MCP service](./cli#mcp-service-in-the-desktop-app) is another option; the two use different ports and tokens and can run at the same time.

## Command line and headless deployment

Windows, macOS and Linux can all start the remote service with `--web-ui`, without opening a desktop window. Use the fully static musl packages on musl-based systems such as Alpine and OpenWrt; these packages support headless WebUI only. See [Getting started](./getting-started) for package selection.

### Startup parameters

```sh
TSCutterGUI --web-ui <port> <media-folder> <export-folder> [--lan [--ipv6]]
```

- Use port `0` to assign a port automatically, or specify 1024–65535.
- The two folder arguments set the default open and save folders. They must exist, and can be the same or contain one another.
- Without `--lan`, the service listens only on IPv4 loopback. `--lan` allows IPv4 LAN access; `--lan --ipv6` enables both IPv4 and IPv6.

### Multi-user account mode

Add an account, then start the service with `--accounts`:

```sh
TSCutterGUI --web-user add alice
TSCutterGUI --web-ui 5360 /data/media /data/exports --accounts --lan
```

The add command prompts for a password twice without echo. Browsers sign in with the username and password, without a pairing code. Folder access, separate workspaces and login state work as in the desktop account service. Accounts inherit the startup folders unless `--input <directory>` and/or `--output <directory>` are supplied when adding them.

Manage accounts from another terminal while the service is running:

```sh
TSCutterGUI --web-user list
TSCutterGUI --web-user password alice
TSCutterGUI --web-user disable alice
TSCutterGUI --web-user enable alice
TSCutterGUI --web-user delete alice
```

The running headless account service applies account changes through filesystem notifications, without restarting or periodically reading the configuration. Resetting a password revokes that user's logins; disabling or deleting an account also stops its workspace. Other users are unaffected. Manage accounts in the desktop settings window while a desktop service is running.

- Up to 32 accounts are supported. `--max-workers <1-16>` sets the retained editor process limit; otherwise the saved setting is used, or four when none is configured. On-demand startup and idle reclamation follow the rules above.
- The command line shares `remote-editing.json` with the desktop. For a separate configuration, pass the same `--config <path>` to account commands and the startup command with `--accounts`. Restart the service after manually changing folder assignments or connection settings.
- For automation, `add` and `password` accept `--password-stdin` to read one password line from standard input. Only salted password hashes are stored.
- Ctrl+C stops the service and its workspaces. If someone is using it, they are listed first, and you need to press Ctrl+C again within 10 seconds. SIGTERM, for example from `kill`, systemd or Docker, stops it right away. Exports in progress are interrupted and unsaved edits are lost. See `--web-ui --help` and `--web-user --help` for full syntax.

### Single-user pairing mode

Without `--accounts`, sign in with the pairing code printed in the terminal; desktop accounts are not used. Enter `pair` to generate a new code, revoke paired browser access and disconnect the current browser. A new browser can pair while another one is connected, and a paired browser can take over with **Continue here** as well.

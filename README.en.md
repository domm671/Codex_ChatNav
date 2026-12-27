# Codex_ChatNav

[简体中文](README.md) · **English**

Codex_ChatNav helps you navigate both regular chats and Codex conversations in the ChatGPT app for Windows. You can jump to a prompt, then go directly to a section of the answer.

- **Navigate from the first prompt.** ChatGPT's own navigation bar may not appear in a conversation with just one to three turns. Codex_ChatNav shows a short line on the left for each prompt. Hover over a line to preview the prompt.
- **Explore an answer by heading.** Click a marker to jump to the prompt and open the answer outline on the right. Click a heading to go straight to that section.

| Navigation in a three-turn conversation | Answer outline for the third prompt |
| :---: | :---: |
| ![Three lines on the left represent three prompts. Hovering over the third line previews that prompt.](docs/images/timeline-light.png) | ![The third answer's outline with the first two heading levels expanded.](docs/images/directory-light.png) |

## Download and run

Codex_ChatNav is an unofficial, standalone app that runs in the Windows system tray. It reads the chat interface through Windows UI Automation. You don't need to install a Codex plugin or modify the ChatGPT app.

[**Download the portable Windows x64 build v1.0.3 (ZIP, about 73 MiB)**](https://github.com/domm671/Codex_ChatNav/releases/download/v1.0.3/Codex_ChatNav-v1.0.3-win-x64.zip) · [Latest release](https://github.com/domm671/Codex_ChatNav/releases/latest) · [SHA-256 checksum](https://github.com/domm671/Codex_ChatNav/releases/download/v1.0.3/Codex_ChatNav-v1.0.3-win-x64.zip.sha256)

**Version 1.0.3 no longer opens an extra ChatGPT window for long regular chats.** The outline updates as you scroll through the current conversation. Exit the running version from the system tray before upgrading.

The portable build includes the .NET runtime. You can run it without installing the SDK or a separate runtime. Developers can also [build from source](#build-from-source).

1. Download the ZIP, right-click it, and select **Extract All**. Keep all the extracted files together. If you download from the Releases page, choose the asset whose name ends in `win-x64.zip`.
2. Double-click **`ChatNav.Desktop.exe`** in the extracted folder. The app starts in the system tray without opening a main window.
3. Switch to the ChatGPT app for Windows, sign in, and open a regular chat or a Codex conversation. Click a marker on the left to jump to a prompt and see the answer outline.
4. To quit or update, right-click the tray icon and select **退出 ChatNav** (Exit ChatNav). To update, extract the new version into a separate folder and start the executable there.

To verify the download, open PowerShell in the folder containing the ZIP. Run `Get-FileHash .\Codex_ChatNav-v1.0.3-win-x64.zip -Algorithm SHA256` and compare the result with the hash in the checksum file.

## Build from source

You'll need Windows x64, the .NET 10 SDK, and a signed-in ChatGPT desktop app. The first full build also requires the x64 version of `TlbImp.exe` from the .NET Framework SDK tools to generate the UI Automation interop assembly.

Open PowerShell in the repository root. Run the build script, which also runs the offline tests. Once the tests pass, start the desktop app.

```powershell
.\build.ps1
.\artifacts\desktop\ChatNav.Desktop.exe
```

Before rebuilding, select **退出 ChatNav** (Exit ChatNav) from the system tray. The build in `artifacts\desktop` requires the .NET 10 Desktop Runtime on your system. The portable release above includes its own runtime.

## Navigate a conversation

When you switch conversations, Codex_ChatNav waits briefly before scanning to reduce flicker. When you click a marker on ChatGPT's built-in navigation bar, the outline can appear as soon as the app identifies the turn. While **核对中** (Verifying) is visible, you can read the headings. Once the message disappears, you can jump to a heading or collapse a section.

- **Find a prompt.** When ChatGPT's built-in navigation bar is available, ChatGPT handles the jump. Otherwise, hover over a short line on the left to preview the prompt, or click it to jump there and open the answer outline. Once the app has indexed the whole conversation, right-click any short line to return to the first prompt.
- **Find a section.** Click a heading in the outline or select **回答开头** (Start of answer). The first two heading levels are expanded by default. You can collapse individual branches or expand and collapse all headings in the current answer.
- **Change settings.** Double-click the tray icon to pause or resume navigation. Right-click it to change the theme, choose whether to prefer ChatGPT's built-in navigation bar, or exit the app.

## Conversation history and privacy

| Conversation type | How Codex_ChatNav reads history |
| --- | --- |
| Codex | Reads the local session index and matching JSONL records under `CODEX_HOME`, which defaults to `%USERPROFILE%\.codex`. |
| Regular ChatGPT chat | Builds a live index from the turns loaded in the current window. As you scroll, the app merges consecutive sections when it can verify that they overlap. |

Codex_ChatNav never opens another ChatGPT window or scrolls the conversation to collect history. It moves to a location only when you select a navigation target.

For regular chats, the app keeps a live index only for the current conversation. If you switch away and return, it rebuilds the index from the content loaded at that point. Changing the theme, pausing navigation for 60 seconds, or leaving the chat window in the background for 60 seconds also resets the reader. You may need to scroll through a long chat again.

Codex_ChatNav uses the interface and local records accessible to your Windows account. ChatGPT itself may connect to the internet to load history. Prompt previews, outlines, and diagnostic output can contain chat content. Review them before sharing.

## Troubleshooting

- **Only part of the conversation appears.** ChatGPT may load only some turns when you open a long chat. Scroll toward earlier messages in small steps so that at least one prompt stays in view between steps. Large jumps, repeated prompts, or attachments without text can make the overlap ambiguous. In that case, the app shows only the section it can verify.
- **The short lines are missing.** Check whether ChatGPT's built-in navigation bar is visible or navigation is paused in the tray. To test the WPF navigation bar, uncheck **优先使用官方导航条** (Prefer the built-in navigation bar) in the tray menu.
- **The build can't find TlbImp.exe.** Check that the .NET Framework SDK tools are installed. To test only the core logic, run `.\build.ps1 -CoreOnly`. This mode skips the desktop build.

## Developer resources

[Implementation and diagnostics (Chinese)](IMPLEMENTATION.md) · [Core index](src/ChatNav.Core/) · [Windows integration](src/ChatNav.Windows/) · [Desktop UI](src/ChatNav.Desktop/) · [Tests](test/) · [Desktop test notes](test/desktop-observations.txt)

<div align="center">

<img src="docs/images/icon.png" alt="YuNotes icon" width="96">

# YuNotes

**Free handwritten notes and PDF annotation app for Windows 10 and 11.**<br>
Write with your pen, mark up lecture slides, search your own handwriting<br>and turn notes into flashcards. No account, no ads, no subscription.

[![Latest release](https://img.shields.io/github/v/release/yoztuerk/YuNotes?label=release&color=5b6bff)](https://github.com/yoztuerk/YuNotes/releases/latest)
![Windows 10 and 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4)
[![License: PolyForm Noncommercial](https://img.shields.io/badge/license-PolyForm%20Noncommercial-555)](LICENSE)

[<img src="https://get.microsoft.com/images/en-us%20dark.svg" alt="Download YuNotes from the Microsoft Store" width="200">](https://apps.microsoft.com/detail/9MZZ8X385HB0)

**[Website](https://yoztuerk.github.io/YuNotes/) · [Download](#download) · [Features](#features) · [FAQ](#faq) · [Build](#build-from-source)**

</div>

![YuNotes on Windows with colourful handwritten maths notes, highlights, a drawn graph and the floating pen toolbar](docs/images/yunotes-editor.webp)

## Why YuNotes?

Looking for something like Goodnotes or Notability on a Windows laptop or tablet? YuNotes is a native Windows app built around the pen, not a website in a window.

- ✍️ **Ink that keeps up.** Pressure-sensitive, low-latency pen strokes with palm rejection.
- 📄 **Write on PDFs.** Import slides or worksheets, write anywhere, and export a clean PDF. Your ink stays editable.
- 🔎 **Search your handwriting.** Find a word in one note or in all of them, including PDF text.
- 🧠 **Study from your notes.** Cover answers with tape, then quiz yourself or flip through flashcards.
- 🔤 **Handwriting to text.** Lasso your writing and turn it into typed text.
- ✨ **AI if you want it.** Connect your own ChatGPT, Gemini or Claude to get study cards, explanations and answers from your notes.
- 🔒 **Your notes stay yours.** They are files on your own PC. No account and no tracking. AI only gets a page when you press a button.

## Download

| | Best for | How |
|---|---|---|
| **[Microsoft Store](https://apps.microsoft.com/detail/9MZZ8X385HB0)** (recommended) | Most people | One click, signed by Microsoft, updated by the Store |
| **[GitHub Releases](https://github.com/yoztuerk/YuNotes/releases/latest)** | Getting new versions first | Download `YuNotes.cer` and install it once to *Local Machine → Trusted People*, then open the `.msix`. After that YuNotes updates itself |

Needs 64-bit **Windows 10 1809 (build 17763)** or newer.

⭐ **If YuNotes is useful to you, a star helps other people find it.** Found a bug or missing something? [Open an issue](https://github.com/yoztuerk/YuNotes/issues/new).

## Features

| Write on PDFs | Find everything again |
|---|---|
| ![A PDF biology worksheet in YuNotes with handwritten labels, answers and highlighted text](docs/images/yunotes-pdf.webp) | ![YuNotes home screen with handwritten notes, folders, tags and a search box for notes and handwriting](docs/images/yunotes-home.webp) |

Click a group to see everything in it.

<details>
<summary><b>✍️ Inking</b>: pen, highlighter, shapes, ruler, tape</summary>

- Pen, highlighter and eraser: erase whole strokes or only what you touch, with a preview of what will be erased
- Pressure-sensitive ink with an adjustable pressure curve and line smoothing
- Pen favorites: save pen color/width combos and switch with **Ctrl+1–5**
- Shapes: rectangle, ellipse, line, triangle, arrow, axes and grid, or draw freehand and hold to snap it into a clean shape
- Ruler: drag and rotate it, and the pen snaps to its edge
- Laser pointer with **Dot** and **Trail** modes; the ink never touches the note
- Tape for studying: cover answers or key terms, tap a strip to reveal it and tap again to hide it (or cover / reveal everything at once); notes reopen fully covered, and exports show what's under the tape
- Study mode for taped notes (**Study** in the title bar, or **F6**): a quiz that goes through the tape strips one at a time right on the page (**Space** shows the answer, **1** Again, **2** Got it), or flashcards made from the strips. Strips you miss get a red dot and come first next time
- Pen button bindings: map barrel, eraser tip and top button to any tool

</details>

<details>
<summary><b>✨ AI</b>: study cards, explain, check my work, tables, ask your notes</summary>

- Optional, and with your own account: click **AI** in the title bar and connect ChatGPT (sign in, or an API key), Gemini or Claude (API key). Using a key can cost money at that company; you can set a monthly limit
- Study cards: AI suggests key terms and formulas, you untick what you don't want, and YuNotes covers the rest with tape
- Explain: lasso anything and get it explained, simpler or with an example, and add the explanation to the page
- Check my work: lasso an exercise you worked out; the first mistake is marked, with a hint before the fix, and you can check again after correcting it
- Make a table: lasso headings, row labels or a list, check the preview, and YuNotes draws the table with your own handwriting in its cells (or typed). Columns you still have to fill in stay wide enough to write in
- Ask your notes (**Ctrl+J**): answers from this note or all of them, with numbers that mark the line they come from. It reads the page you're on first, and shows which pages came next
- Summary page: adds a typed page with key ideas, formulas and what to review
- Formulas in answers are typeset like in a textbook, in the panel and on the page
- Read with AI in **Convert to text**: formulas and difficult handwriting, as text or LaTeX
- Nothing is sent until you press a button, and the panel says what is sent and to whom. Keys are stored encrypted on your PC and are never part of a backup
- AI can be wrong, so check its answers. To hide it completely: **Settings → AI**

</details>

<details>
<summary><b>🎯 Selection &amp; editing</b>: lasso, handwriting to text, stickers</summary>

- Lasso and rectangle select; move, resize, rotate (drag the round handle, **Shift** for 15° steps), duplicate, recolor and change line width of the selection
- Type text or paste images straight onto the page
- Convert handwriting to text: lasso it, check what was read, then swap the ink for a text box or copy the text
- Stickers: save a lasso selection (a diagram, a stamp, a signature), optionally with the PDF behind it, or just a piece of a PDF, and drop a copy into any note
- Screenshot tool: capture a region and copy, save or insert it into the page
- Undo and redo for ink, page changes and templates

</details>

<details>
<summary><b>📄 Documents</b>: PDF import and export, templates, backup</summary>

- Import PDFs as note backgrounds, select and copy their text, and add pages from other PDFs
- Import notes from other apps (**Import** on the home screen, or open the file from File Explorer): Notability `.note` and GoodNotes `.goodnotes` files come in with their handwriting, PDFs and pictures, and GoodNotes shapes and tape as well. Typed text isn't imported yet; YuNotes tells you when a GoodNotes notebook had some (export it from GoodNotes as PDF to keep everything)
- Move a note to another folder from the editor: **Share → Move to folder…**
- Export to PDF (ink as vectors, text boxes as real selectable text) or PNG, for all pages or a page range
- Share a note as a PDF or as images through the Windows share window (Mail, Teams, Nearby sharing, …)
- Page templates: blank, grid, dots, lined, Cornell, with adjustable spacing
- Your own templates: make one from an image or the first page of a PDF (a planner, music staff, your school's paper) and use it for new notes or on blank pages; new pages continue the same paper
- Default template per folder: new notes in that folder start with it
- Widen a page to the left or right (it snaps to match neighbouring widened pages), or keep scrolling past the end to add a page
- Make room to write: with the Page size tool, drag down inside a page to open blank space at that line (the PDF below moves down with it, e.g. between two exercises), or drag up to close it again. Saved and exported PDFs keep the space, and the PDF text stays selectable
- Go to page: click the page number in the title bar (or press **Ctrl+G**), type a number and press Enter
- Page sorter: reorder, delete and jump between pages; bookmark pages
- Autosave and version history: preview an earlier version next to the note, then restore it if you want
- Backup and restore (**Settings → Storage**): everything in one `.zip` (notes, folders, tags, pins, stickers, templates and optionally settings). Restoring never overwrites: notes you have are skipped, changed ones come back as a copy
- `.yunote` files are SQLite, so every stroke stays editable after you close and reopen

</details>

<details>
<summary><b>🔎 Finding things</b>: handwriting search, tags, smart folders</summary>

- Find in note (**Ctrl+F**) searches your handwriting, PDF text and text boxes
- Search from Home looks inside every note, not just titles
- Tags: tag notes from Home, filter by tag across folders from the sidebar, or search `#tag`
- Smart folders: saved searches such as "tagged #exam, edited in the last 7 days" that gather matching notes from every folder

</details>

<details>
<summary><b>🗂️ Organizing</b>: folders, tabs, side by side</summary>

- Home screen with folders (with colors), pinned notes, a "continue where you left off" row, and sorting by date, name or folder
- Trash and Archive, with restore
- Right-click a note to move, tag, archive or delete it, or to show its file in File Explorer. With several notes ticked, the menu works on all of them
- Select several notes (**Select**, **Ctrl+A**, **Shift+click** for a range) to move, tag, pin, archive, trash or export copies of them all at once
- Tabs: keep several notes open in one window (**Ctrl+T**, **Ctrl+W**, **Ctrl+Tab**, or Ctrl+click a note on Home); each tab keeps its own undo history
- Windows like a browser: drag tabs to reorder them, drag one out into its own window or onto another window's tabs, or right-click a tab to move it. Opening a note from File Explorer adds a tab to the YuNotes that's already open instead of starting a second copy
- Side by side: open a second note read-only next to the one you're editing

</details>

<details>
<summary><b>🎤 Presenting</b>: full screen with laser pointer</summary>

- Presentation mode (**F5**): full screen, page fitted to the screen, laser pointer ready; arrow keys step pages and **Esc** exits

</details>

<details>
<summary><b>🖐️ Input &amp; look</b>: palm rejection, zoom, themes</summary>

- Configurable palm rejection; touch pans and zooms, your hand never draws
- Pinch-to-zoom and an optional zoom slider
- Zoom menu in the title bar: fit width (**Ctrl+9**), fit page (**Ctrl+8**), 100% (**Ctrl+0**), zoom in/out (**Ctrl+=** / **Ctrl+-**), and a zoom lock so pinching never changes it by accident
- Each note reopens at the zoom and spot where you left it
- Floating toolbar you can dock to any edge or drag anywhere, resize, and reorder or hide tools in; fold rarely used tools into groups with their own icon
- Light, dark or system theme with a liquid-glass toolbar
- Works with screen readers (every button is named) and follows Windows contrast themes
- Automatic updates for GitHub installs (can be turned off in Settings)

</details>

## FAQ

**Is YuNotes free?**
Yes, with no ads, subscription or account. The source code is public under the [PolyForm Noncommercial license](LICENSE), which covers personal, school and other noncommercial use.

**Can it open Goodnotes or Notability files?**
No. Export your notes to PDF there, then import the PDFs. YuNotes is an independent project and not connected to either app.

**Do I need a pen?**
No, a mouse and keyboard work too. A pen feels best, because YuNotes uses its pressure, eraser and buttons.

**Do my notes sync?**
YuNotes has no sync of its own. Notes are files in `Documents\YuNotes`, and you can back everything up to one `.zip`.

**Does YuNotes send my notes to an AI?**
Only if you connect one, and only the pages needed when you press a button. They go straight from your PC to the company you chose, under its terms.

**Does it run on Mac, iPad or Android?**
No, only on Windows.

---

## Build from source

### 📋 Prerequisites

| Tool | Notes |
|------|-------|
| [.NET 8 SDK (x64)](https://dotnet.microsoft.com/download/dotnet/8.0) | Verify with `dotnet --version` → `8.0.x` |
| [Visual Studio 2022](https://visualstudio.microsoft.com/vs/community/) | Workload: **.NET Desktop Development** · Component: **Windows App SDK C# Templates** |

> 💡 **VS Code alternative:** install the C# Dev Kit extension and the [Windows App SDK runtime](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads) (x64, Runtime + Singleton installer).

### ▶️ Run

Open `YuNotes.sln` in Visual Studio and press **F5**. Visual Studio deploys YuNotes as a package, which it needs to find its icon font.

From the command line, build an unpackaged copy into its own folder and run that:

```powershell
dotnet build src/YuNotes/YuNotes.csproj -c Debug -p:WindowsPackageType=None -p:OutDir="$PWD\src\YuNotes\bin\x64\DevUnpackaged"
```

```powershell
.\src\YuNotes\bin\x64\DevUnpackaged\YuNotes.exe
```

> ⚠️ Plain `dotnet run` starts the packaged app without its package, so every toolbar icon shows as an empty box.

### 🧪 Tests

Unit tests cover the parts that don't need a window: the note file format and its upgrades, PDF saving, shape recognition, the pressure curve, search, smart folders, tags, inserted page space and the AI features (without contacting any service). They also run in CI before every release.

```powershell
dotnet test tests/YuNotes.Tests
```

> 📄 Note files record their format version (SQLite `PRAGMA user_version`, see `DocumentService.CurrentSchemaVersion`). To change the format, bump the version and add one upgrade step in `MigrateTo`. Files from a newer YuNotes are refused instead of being overwritten.

### 🚀 First run

| Data | Location |
|------|----------|
| Notes (`.yunote` files) | `%USERPROFILE%\Documents\YuNotes` |
| App settings | `%LOCALAPPDATA%\YuNotes\settings.json` |
| AI keys and sign-in (encrypted) | `%LOCALAPPDATA%\YuNotes\ai-credentials.bin` |
| Pen / palm rejection / color presets | Settings page — gear icon, top right |

---

## 📁 Project layout

```
src/YuNotes/
├── Views/        HomePage · EditorPage · SettingsPage (each split into partial files by area)
├── Controls/     InkCanvasControl · PageCanvas (both split by area) · ColorPicker · WidthPicker · LiquidGlassBackdrop
├── Models/       Document · Stroke · ShapeGeometry · AppSettings
├── Services/     DocumentService (SQLite) · PDF import/export · SearchIndex · VersionHistory · NoteTags · UpdateService · Ai/ (ChatGPT, Gemini, Claude)
├── Rendering/    Win2D page renderer · PDF vector writer
├── Input/        PalmRejection · PenButtonRouter · PressureCurve
├── Tools/        ITool + Pen · Highlighter · Eraser · Text · Image · Lasso · Rect · Shape · Laser
└── Themes/       Fluent colors & styles (light, dark, high contrast)

tests/YuNotes.Tests/   xUnit tests (dotnet test)
```

## License

[PolyForm Noncommercial 1.0.0](LICENSE): free to use, change and share for noncommercial purposes.

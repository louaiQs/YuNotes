# AI features for YuNotes: plan and status

Updated 13 December 2026. The features below are built and compile, and the unit tests pass. Ask, Explain, Check my work and the Study cards suggestions were tried on a handwritten note with a ChatGPT plan. **Gemini and Claude have not been tried with a real account yet.** See [What is left](#what-is-left).

## The short version

AI in YuNotes is for studying, because that is where the app already has something others don't: tape, a quiz and flashcards that work on the handwritten page itself.

People connect the AI they already use: ChatGPT, Gemini or Claude. There is no YuNotes account and no server to pay for. Until someone connects one, the only thing they see is an **AI** button, and Settings can hide that too.

## Rules every AI feature follows

1. **Nothing is sent until you press a button.** No background reading, no suggestions while you write.
2. **You approve what changes.** AI never rewrites ink; Make a table only moves it, after you saw the preview. Each accepted result is one undo step.
3. **It shows where an answer came from.** Answers link to the page and the line, and say so when your notes don't cover the question.
4. **It helps you learn.** Checking your work gives a hint before the fix, and Explain and Ask never see what is hidden under tape.

## What is built

| Feature | Where | What it does |
|---|---|---|
| **Study cards** | AI menu | Suggests key terms and formulas to cover. The ones you keep become real tape |
| **Explain** | AI menu, or lasso and the selection bar | Explains the selection. Simpler, with an example, or added to the page |
| **Check my work** | AI menu, or lasso and the selection bar | Goes through your steps line by line, marks the first mistake, gives a hint, then the fix. Can check again after you corrected it |
| **Make a table** | AI menu, or lasso and the selection bar | Finds the rows and columns in the selection and shows them. Accepted, the handwriting moves into a ruled table, or is replaced by typed text. Not tried with a real account yet |
| **Read with AI** | Convert to text dialog | Reads formulas and difficult writing, as text or LaTeX |
| **Ask your notes** | AI menu or Ctrl+J | Answers from this note or all notes while it is being written, with links to the place. Reads the page in view first, then the 7 that fit the question best; the panel says the order before and after |
| **Summary page** | AI menu | Adds a typed page: key ideas, formulas, what to review |

Formulas in answers are written by the AI as LaTeX and typeset with [CSharpMath](https://github.com/verybadcat/CSharpMath) (MIT), in the panel and on the page. One it can't draw is shown as ordinary text, such as x² or a/b. Copying an answer gives ordinary text too.

Not built: **Tidy up** (suggesting titles, tags and folders), and Windows' own built-in model.

Left out on purpose: writing in your handwriting, finishing your sentences, and lecture recording (YuNotes has no audio, so that is its own project).

## Connecting

| Service | How | What it costs the user |
|---|---|---|
| **ChatGPT** | Sign in with ChatGPT in the browser, or an OpenAI API key | Nothing extra with a plan that allows it (Go, Plus, Pro or Business). With a key, per use |
| **Gemini** | Key from Google AI Studio | Some models have a free tier |
| **Claude** | Key from the Claude Console | Per use |

- For keys, YuNotes opens the right page, notices when a key has been copied, checks it, and is done.
- Claude has no sign-in here because Anthropic doesn't let other apps use a Claude subscription.
- Keys and sign-ins are encrypted for the Windows user in `%LocalAppData%\YuNotes\ai-credentials.bin`. They are never in `settings.json`, so they can't end up in a backup `.zip`.
- A monthly limit ($5 unless changed) applies to keys. The amount is worked out from the services' list prices, so it is an estimate.

## How tape lands in the right place

Asking a model for coordinates on a picture gives strips that are slightly off. Instead:

1. YuNotes numbers every word it knows on the page, from the same word boxes search uses. Ink Windows couldn't read, often a formula, is grouped and numbered as well.
2. The page picture and the numbered words are sent.
3. The model answers with word numbers, in a fixed format.
4. YuNotes joins those boxes into one strip per line.

A strip can only sit on writing that is really there. If the page changed while waiting, that strip is left out.

## How the source numbers land in the right place

Every line of writing gets a number, drawn in red beside it on the picture that is sent. The answer names those lines, and YuNotes turns them into [1], [2] and so on. A tall page is sent as several pictures, so handwriting stays readable. A number that is on no line is dropped.

## How a table is made

The selection goes out as a picture with its numbered words. The AI answers with rows of cells, each with its text and the numbers of its words. YuNotes finds the strokes of those words, sizes the cells and moves the strokes there, so the AI never places anything itself. If a cell has no ink of its own (PDF text, or a word Windows joined to its neighbour), only a typed table is offered.

## Where it is in the code

- `Services/Ai/`: one file per service behind `IAiProvider`, sign-in, key storage, `AiService` (which service, limit, cost), `AiTasks` (what is asked and how answers are read), `AiWords` (numbering, strips), `AiTable` (which ink goes in which cell, cell sizes), `AiPageFinder` (which pages fit a question). No UI, so it has unit tests (`tests/YuNotes.Tests/AiTests.cs`).
- `Views/EditorPage.Ai.cs` (panel, Explain, Check my work), `EditorPage.AiTable.cs`, `EditorPage.AiStudy.cs` (Study cards, Summary page), `EditorPage.AiAsk.cs`.
- `Views/AiConnectDialog.cs` and `SettingsPage.Ai.cs`: connecting and settings.

The note file format didn't change: results are ordinary tape, text boxes and pages. Text inside a note or PDF is treated as content, never as instructions, and the model gets no tools, so a PDF with hidden instructions can at worst cause a bad answer.

## What is left

**Try it for real**

- [ ] Connect each of the three once, and use every feature once
- [ ] Try Study cards and Check my work on about 20 of your own pages. Good enough means: at least 8 of 10 suggested strips are ones you would keep, and no correct line is marked wrong
- [ ] Compare the models on those pages and pick the defaults from what they get right

**Check before releasing**

- [ ] Sign in with ChatGPT: OpenAI offers this to open-source apps that run on the user's own PC. YuNotes' source is public, but PolyForm Noncommercial isn't an open-source licence in the usual sense. Ask OpenAI first. Without it, ChatGPT still works with an API key
- [ ] Add the ChatGPT logo to the "Continue with ChatGPT" button, as OpenAI's guidelines ask
- [ ] Gemini: Google's terms want users to be 18 or older, let Google use data from the free tier, and allow only paid use for apps offered to people in the EEA, Switzerland and the UK
- [ ] Check the age rules of all three, since some YuNotes users are under 18
- [ ] Store: say in the listing and in Partner Center that YuNotes uses live generative AI (policy 11.16), and publish a privacy policy that says what is sent, to whom and when (10.5.1, 10.5.2). Report links and asking before the first send are built
- [ ] Website: add one sentence about optional AI next to "no account"

## Sources

- [Microsoft Store policies](https://learn.microsoft.com/en-us/windows/apps/publish/store-policies)
- [Gemini API terms](https://ai.google.dev/gemini-api/terms)
- [Windows' built-in language model](https://learn.microsoft.com/en-us/windows/ai/apis/phi-silica)

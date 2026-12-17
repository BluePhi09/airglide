# airglide

airglide is an open-source version of skydive, the desktop assistant chatgpt launched. it is a native mac app that lives in the menu bar. you talk or type, and it answers out loud, points at things on your screen and works in your apps. you pick the model: a cloud one, a local one or your own endpoint.

site: [getairglide.pages.dev](https://getairglide.pages.dev)

https://github.com/user-attachments/assets/db482a0a-c138-4742-be3a-e120964447fd

## clips

click a row to play it.

### mac

<details>
<summary><b>voice</b> · talk to it and it answers out loud</summary>

https://github.com/user-attachments/assets/fb4fe962-3551-4ad7-9f56-78e79058f2a3

</details>
<details>
<summary><b>charts</b> · select a table, ask for a chart, then ask for a pie chart</summary>

https://github.com/user-attachments/assets/e5f19fd8-69f7-4cd6-aa09-286797088e5f

</details>
<details>
<summary><b>email drafts</b> · ask it to email the chart. it saves an unsent draft and shows you the file</summary>

https://github.com/user-attachments/assets/c4ca4cd6-019c-46cf-adae-cf3cc8e878a7

</details>
<details>
<summary><b>diagrams</b> · describe a diagram. it draws each part as you speak and saves a png</summary>

https://github.com/user-attachments/assets/2ae00f88-9058-44bc-9992-ee19097b15b1

</details>
<details>
<summary><b>vector clock</b> · ask for a clock. it draws one, sets the hands to 10:10 and saves an svg</summary>

https://github.com/user-attachments/assets/b290af98-03f5-4491-a446-9144837bf02b

</details>
<details>
<summary><b>app control</b> · tell it to switch apps. it opens a chrome tab, then calculator, and presses 7, 8, 9</summary>

https://github.com/user-attachments/assets/65cf0de7-9e23-48e2-8612-95cf951802ec

</details>

### windows

[Airglide-Windows.zip](https://github.com/castor639/airglide/releases/download/windows-v0.1.1/Airglide-Windows.zip) is a portable build for x64 windows 10 (2004 or later) and windows 11. unzip it and run `Airglide.exe`. setup and known limits are in the [release notes](https://github.com/castor639/airglide/releases/tag/windows-v0.1.1), and the source is in [Windows](Windows). every request in these clips is spoken, and each clip is one continuous take at real speed, recorded with 0.1.1.

the mouse pointer doesn't show in these recordings because windows hides it on a vm with no mouse attached. the clicks are real.

<details>
<summary><b>full demo</b> · about 68 seconds, one take at real speed, every request spoken</summary>

VIDEO-URL-PLACEHOLDER: full demo

</details>
<details>
<summary><b>voice</b> · CAPTION-PLACEHOLDER</summary>

VIDEO-URL-PLACEHOLDER: voice

</details>
<details>
<summary><b>charts</b> · CAPTION-PLACEHOLDER</summary>

VIDEO-URL-PLACEHOLDER: charts

</details>
<details>
<summary><b>email drafts</b> · CAPTION-PLACEHOLDER</summary>

VIDEO-URL-PLACEHOLDER: email drafts

</details>
<details>
<summary><b>vector clock</b> · CAPTION-PLACEHOLDER</summary>

VIDEO-URL-PLACEHOLDER: vector clock

</details>
<details>
<summary><b>app control</b> · CAPTION-PLACEHOLDER</summary>

VIDEO-URL-PLACEHOLDER: app control

</details>
<details>
<summary><b>diagrams</b> · CAPTION-PLACEHOLDER</summary>

VIDEO-URL-PLACEHOLDER: diagrams

</details>

## parallel assistants

ask while airglide is busy and the request waits its turn on the same assistant. say "meanwhile…" or "in parallel…" to run something alongside in another assistant, up to three at once. a finished extra assistant closes by itself after a few seconds, unless it still shows or plays something, like a panel on the other screen, the movie editor or music. hover over it to keep it open, or close it sooner with ×.

## download

[Airglide-Mac.dmg](https://github.com/castor639/airglide/releases/latest/download/Airglide-Mac.dmg) for apple silicon macs on macos 14 or later. the build is ad hoc signed, so macos asks you to approve it the first time: system settings, privacy & security, open anyway.

[Airglide-Windows.zip](https://github.com/castor639/airglide/releases/download/windows-v0.1.1/Airglide-Windows.zip) for x64 windows 10 (2004 or later) and windows 11. the build is unsigned, so windows smartscreen warns you the first time: more info, run anyway.

## build

you need macos 14 or later and xcode 16 or newer. the package has no third-party dependencies.

```sh
./build.sh
open dist/Airglide.app
```

no api key yet? run `open dist/Airglide.app --args --demo` for a short preview.

`swift test` runs the tests. the mp4 files are in [clips](clips).

mit license. airglide is independent and has no affiliation with openai.

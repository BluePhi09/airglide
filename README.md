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

<details>
<summary><b>full demo</b> · about eighty seconds in one take, every request spoken, one "allow once" to close a tab</summary>

https://github.com/user-attachments/assets/f07bf69a-9a81-4626-aa91-f7721bc09276

</details>
<details>
<summary><b>voice</b> · it answers on screen, turns the answer red, makes it bigger, clears it and opens calculator</summary>

https://github.com/user-attachments/assets/0b5a68bf-18ee-4fcc-a1ab-e1c404561186

</details>
<details>
<summary><b>charts</b> · a bar chart from five spoken numbers, then a pie chart, a donut chart and a bar chart again</summary>

https://github.com/user-attachments/assets/67d43464-33b2-4998-999a-8738d4437f1c

</details>
<details>
<summary><b>email drafts</b> · it makes a bar chart and a pie chart, drafts it to an example.com address as an unsent .eml and opens the folder in file explorer</summary>

https://github.com/user-attachments/assets/bd4aab6c-40c9-4af1-b11b-53e6c3f756a1

</details>
<details>
<summary><b>vector clock</b> · it draws a clock, sets it to 10:10, adds fine ticks and saves it as meridian</summary>

https://github.com/user-attachments/assets/cc5c1a2a-4cfd-4633-bc34-b33a8ab466b4

</details>
<details>
<summary><b>diagrams</b> · it starts a live diagram, adds four parts as you speak and saves a png</summary>

https://github.com/user-attachments/assets/db5684c6-f155-4546-acd7-b7420692af39

</details>
<details>
<summary><b>app control</b> · it switches to edge, scrolls, opens a new tab, closes it after one "allow once", then opens calculator and adds 2 and 2</summary>

https://github.com/user-attachments/assets/b81a1179-cc69-4b9a-85b9-ed6ee0485ac7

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

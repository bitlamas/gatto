# The work audition

Run `gatto audition <model>` to give a model longer work and get a report. It takes much longer than the check. It gives no score and sets no mark. It works on Windows only, in a terminal of its own, on a model that gatto serves.

## What the model does

- fix a script, then change it
- check claims against a folder of code
- take numbers from a log
- use a small calendar service that gatto runs on this PC

gatto draws new values for each run, so the model cannot know the answers from before. The tasks run in the sandbox (sandbox.md) and write only in their own folder. They can read other files and use the network.

## Start and stop

- `--effort <level>` sets how much the model thinks in this run.
- `Esc` or `Ctrl+C` stops it. gatto keeps what it measured until then.
- If the server of the model is not running, gatto starts it and stops it at the end.

## The report

At the end gatto asks if it must open the page in your browser. The page has the result of each task and the numbers of this run, for example the tokens written, the speed and the largest context.

Each run has a folder in `~\.gatto\audition\work\`:

- `report.html`: the page
- `GRADING.md`: what gatto asked and what it found
- the transcripts of the tasks, and the files the tasks left

The file `index.html` in `~\.gatto\audition\work\` lists every run. The transcripts keep the text of each file a task read, so look at them before you share a folder.

# Check a model

Run `gatto audition <model> --lite`. The model does five short tasks with gatto's real tools, and gatto itself looks at the tools it called, the files and the answers. No other model judges it. Setup calls this the check.

## The five tasks

1. run a command
2. use two tools in order
3. edit a file
4. recover from a wrong path
5. not invent the contents of a file that does not exist

A model passes with four of the five. It fails if it made up a value, even with four. gatto stops early when the result is already clear.

The exit code is 0 if the model passed, 1 if it failed, and 2 if gatto could not run the check. If another model runs at the same time, gatto asks first, because it can change the result.

## The marks

The list of models in `gatto model` shows three marks:

- 🗹 **tested by gatto**: the gatto project tested this file, and the result comes with gatto
- ★ **passed on this machine**: the last check of this file on this PC passed
- 🗷 **failed on this machine**: the last check of this file on this PC failed

After the first two, **fell short** names the tasks the file did not always do. A mark is for one exact file. If you replace the file, the mark goes away until you check the new one.

⚠ A mark says only that the model can use the tools. It does not say that the model is good, fast or better than another one. For longer work, use the work audition (work-audition.md).

## If it failed

- Run the check again. A model can fail once and pass the next time.
- Try a larger quant of the same model, or another model (choose-a-model.md).
- A model that failed still works in a session. gatto never blocks it.

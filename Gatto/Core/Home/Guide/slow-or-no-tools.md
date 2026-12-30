# It is slow, or uses no tools

## The first answer takes minutes

The model loads from the disk into memory. The next answers are fast while the server runs. gatto leaves it running when you quit, so the next session does not wait (serve-a-model.md).

## Every answer is slow

Usually a part of the model runs from system memory and not on the graphics card. `gatto serve start <model>` shows how many layers are on the card. Use a smaller file or a smaller context (tune-a-model.md).

- A model that thinks is slow before it answers. Lower the level with `/effort` (thinking-and-effort.md).
- Another program can use the card, for example a game, a video or a second model.

## One answer in a long conversation is slow

The model reads the whole conversation again. This happens after a summary, after `/model` or `/role`, and when a session continues after the server stopped. For a new job, start with `/new`, which keeps the conversation short.

## It answers, but does nothing

The model writes about a command in place of running it, or shows a file and does not save it.

1. Run `gatto audition <model> --lite`. It tests if this model can use tools (check-a-model.md).
2. If it fails, use another model. Some models cannot do it (choose-a-model.md).
3. If it passes, type `/tools`. The role can have no tool for the job. `/role default` gives all of them.
4. Say what you want done: **write this to notes.md**, and not **how would you write it?**

## It repeats itself, or forgets

Look at **ctx** on the last line of the screen. When it is high, the model has little room left (context.md). Start again with `/new`.

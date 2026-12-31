# When the context fills

The context is all the model can hold at one time: your messages, its answers, the files it read and its instructions. When 80% of it is full, gatto asks the model for a summary and continues from that. You do not have to do anything.

## What you lose

The model keeps the summary and the request it works on, and forgets the rest. The full conversation stays saved on this PC. After a summary, tell the model again what matters most, or point it to the file.

## See and control it

- The last line of the screen shows how full it is, for example **ctx 42%**.
- `/context` shows what fills it: instructions, tools, files and messages.
- `/compact` makes the summary now. It also keeps the facts worth keeping, if memory (memory.md) is on.
- `/new` starts empty. For a new job, this is better than a summary.

## Change when it happens

Set `auto_compact` in `gatto.json` to a number from `0.5` to `0.95`, or to `false` to turn it off. The default is `0.8`. A project can set its own number, or turn it off (change-a-setting.md).

If it is off, gatto leaves old tool output out of what it sends when 90% is full, and goes down to 60%. It does not touch your messages or the answers. Subagents always work this way.

## Make the context last longer

- Ask for a part of a large file and not for all of it.
- Give a long search to a subagent (subagents.md). Only its answer comes back.
- Give the model more context, if this PC has the memory (tune-a-model.md).

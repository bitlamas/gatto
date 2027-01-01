# Settings: permission, memory and extensions

These keys of `~\.gatto\gatto.json` set what gatto may do, what it reads and what it sends. A change is valid from the next start (change-a-setting.md).

- `context_files` (object; home): which project notes gatto reads at launch.
- `context_files.compat` (boolean, default false; home or project): also read other harnesses context files, not only GATTO.md.
- `context_files.home` (boolean, default true; home or project): read the GATTO.md in your gatto folder as the first layer, under any project file.
- `wild` (boolean, default false; home or project): start every session from this home in wild mode: no permission prompts. a project's .gatto\config.json with "wild": false still forbids it, and /wild never keeps it off in one project. /safe turns it off for one session.
- `inbox` (object; home): this seat's inbox, where other AI tools on this PC write to gatto.
- `inbox.enabled` (boolean, default false; home): open this seat's inbox from launch, the folder /inbox opens with no argument, so other AI tools on this PC can write to gatto. letters already there wait for your first message; /inbox hands them over at once. the plain face has no inbox.
- `inbox.pause` (boolean, default false; home or project): pause the inbox after 6 letters arrive with no message from you, until you type /inbox. off, gatto keeps answering letters; on, it stops two AI tools from writing to each other without you.
- `sandbox` (object; home): where the shell may write.
- `sandbox.enabled` (boolean, default false; home or project): start every session from this home in sandbox mode: the shell may write only inside the project, sandbox.grants, the NuGet caches and a temp folder gatto gives it. a project's .gatto\config.json can turn it on, never off.
- `sandbox.grants` (array of string, default []; home): full paths of existing folders the shell may also write in sandbox mode.
- `deny_reason` (boolean, default false; home or project): after denying a tool call, offer to type a reason the model will read.
- `memory` (object; home): the memory files gatto may write and recall.
- `memory.enabled` (boolean, default true; home or project): allow memory. false stops memory_write and keeps memory out of the prompt.
- `memory.index_budget` (integer; home or project): tokens the memory index may use. unset lets gatto derive it from the context window.
- `skills` (object; home): the skill folders gatto reads from the home and the project.
- `skills.list` (boolean, default true; home or project): tell the model which skills exist. false keeps the list out of the prompt; /skills and /<name> still work.
- `skills.parents` (boolean, default false; home or project): also read the skills of every folder above the one gatto starts in, the nearest first.
- `update_check` (boolean; home): may gatto ask github whether a newer release exists. absent means never asked, and nothing is sent.
- `extensions` (object; home): which extensions run, and where more come from.
- `extensions.off` (array of string, default []; home): extensions turned off, by source name. an off extension is not compiled or run at launch. /extensions turns one on or off.
- `extensions.repos` (array of string, default []; home): repositories extensions are added from, each as owner/repo. /extensions repo add writes one.

What you allowed with **Yes, always allow** is not here. It is in `/permissions` (permission.md).

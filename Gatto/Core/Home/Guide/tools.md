# Tools

Type `/tools` to see the tools the model can use in this session. A tool is the only way for the model to do something on your PC.

## Always there

- `read_file`: read a file or a picture
- `write_file`: write a file
- `edit_file`: change a part of a file
- `glob`: find files by name
- `grep`: search in files
- `shell`: run a PowerShell command and read its output
- `run_agent`: give a job to a second copy of itself (subagents.md)

## If memory is on

- `memory_write`: write a fact about the project
- `recall_memory`: search the facts and the old conversations (memory.md)

## From the extensions that come with gatto

- `web_search`, `web_fetch`: search the web, read a page (search-the-web.md)
- `ask_user`: ask you a question with choices

## Which of them ask first

Reading, searching and the memory need no permission. Writing or changing a file, running a command and using the web do (permission.md).

## Add or remove a tool

- An extension can add a tool. To remove its tools, turn the extension off (extensions.md).
- A role can leave tools out, for example a role that only reads (write-a-role.md).
- gatto does not use MCP servers. A project cannot add a tool.

# Change a setting

The settings are in `~\.gatto\gatto.json`, a text file. Change it in any editor and start gatto again. If gatto cannot read a value, it does not start, and the message names the key.

## Which file holds what

- `~\.gatto\gatto.json`: your settings, for every project
- `.gatto.json` in a project: five settings for that folder and the folders below it
- `~\.gatto\models\<model>\profile.json`: one model (model-profile.md)
- `~\.gatto\roles\<role>.json`: one role (write-a-role.md)

## How a setting is written

A name with a point, such as `mouse.wheel_lines`, is a key inside another one:

```
{
  "theme": "dark",
  "mouse": { "wheel_lines": 5 }
}
```

In a path, write `\\` for each `\`. An editor such as VS Code completes the names and marks an error. It reads them from the schema that the first line of the file names.

## What a project can change

- `memory.enabled`: `false` turns memory off
- `auto_compact`: `false` turns the summary at 80% off
- `wild`: `false` forbids wild mode
- `sandbox.enabled`: `true` turns the sandbox on
- `context_files.compat`: `true` or `false`, read `AGENTS.md`, `CLAUDE.md` and the skills in `.claude\skills\`

For the first four, the opposite value does nothing. gatto also refuses a `.gatto.json` with another key.

## Every key of gatto.json

What each one does is on three pages: models and search (settings-models.md), the screen and the session (settings-session.md), and permission, memory and extensions (settings-permission.md).

`endpoints`, `endpoints.<name>.base_url`, `endpoints.<name>.key_env`, `endpoints.<name>.context`, `endpoints.<name>.thinking`, `endpoints.<name>.models`, `default_endpoint`, `defaults`, `defaults.<name>.model`, `defaults.<name>.effort`, `llama_server`, `context_files`, `context_files.compat`, `context_files.home`, `theme`, `glyphs`, `reasoning`, `search`, `search.providers`, `search.exa`, `search.exa.api_key`, `search.firecrawl`, `search.firecrawl.api_key`, `search.parallel`, `search.parallel.api_key`, `search.tavily`, `search.tavily.api_key`, `search.searxng`, `search.searxng.url`, `weights_root`, `think`, `alt_screen`, `on_exit`, `on_exit.dump`, `on_exit.stop_server`, `default_role`, `wild`, `inbox`, `inbox.enabled`, `inbox.pause`, `sandbox`, `sandbox.enabled`, `sandbox.grants`, `mouse`, `mouse.enabled`, `mouse.wheel_lines`, `mouse.copy_on_select`, `auto_compact`, `deny_reason`, `memory`, `memory.enabled`, `memory.index_budget`, `skills`, `skills.list`, `skills.parents`, `update_check`, `extensions`, `extensions.off`, `extensions.repos`

# Thinking and effort

In a session, type `/effort` and pick a level. To turn thinking off, type `/effort none`. Some models have the levels **low**, **medium**, **high**, **xhigh** and **max**, and some have only **none** and **on**. gatto shows only the levels the model has.

⚠ A new level in the middle of a conversation makes the model read the whole conversation again before the next answer.

## For this session, or for always

- `/effort <level>`: now, and saved as this model's default
- in the list of `/effort`, `Enter` saves the level, and `s` uses it for this session only
- `gatto -p "..." --effort <level>`: this run only. A session does not take `--effort`
- `think` in `gatto.json`, set to `false`: thinking starts off for each model that has only **none** and **on**, if no level is saved for it

For a model with levels, a level in the role file wins over a saved level. With none of these, it starts at **medium**.

## Where the thinking is on the screen

gatto folds the thinking into one row when it ends. Nothing is lost.

- `Ctrl+R`, or a click on the row, opens and closes it
- `Ctrl+↑` and `Ctrl+↓` move between the rows that open
- `reasoning` in `gatto.json`, set to `expanded`, keeps the thinking open

## If the model has no levels

gatto says **this model doesn't support changing the reasoning mode** when the model's own template has no switch. Some of these models always think, and some never do. If you know what the model needs, write the levels in `thinking` in its `profile.json`. Each level holds the fields that gatto adds to the request:

```
"thinking": {
  "none": { "chat_template_kwargs": { "enable_thinking": false } },
  "high": { "chat_template_kwargs": { "enable_thinking": true } }
}
```

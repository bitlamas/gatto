# Tune a model

The largest gain is to have the whole model on the graphics card. If a part of it runs from system memory, use a smaller quant or a smaller context first. The other changes are small in comparison.

All the keys are in the model's `profile.json` (model-profile.md). Change one key at a time. Then stop the server and start a new session.

## More speed

1. Run `gatto serve start <model>`. The server's output says how many layers are on the card.
2. If not all of them are, take a smaller file of the same model (switch-model.md), or lower `context`. Then set `gpu_layers` to 99, which is all of them.
3. Only if a MoE model does not fit on the card: keep `gpu_layers` at 99. Add `"--n-cpu-moe", "8"` to `extra_args`. Raise the number until the model starts. This is usually faster than fewer layers on the card. It puts a part of the model in system memory, so do not use it with a model that fits.
4. If only long prompts are slow, add `"-ub", "1024"` to `extra_args`. It uses more memory.

A model that thinks also takes longer to answer. A lower level is faster (thinking-and-effort.md).

## More context

1. Set `cache_type_k` and `cache_type_v` to `q8_0`. The context then uses about half the memory of `f16`. It needs flash attention on, which is `"-fa", "on"` in `extra_args`.
2. Raise `context`, for example from 32768 to 65536. The model's own maximum is the limit.
3. If the server does not start, the memory is not enough. Go back one step.

gatto writes `q8_0` and `"-fa", "on"` itself on most cards. On a card where flash attention is slow, it writes `f16` and `"-fa", "off"`. Leave these two as they are.

## Measure the change

Run `gatto audition <model> --lite` before and after. Its report gives the speed in tokens for each second. The same command tells you if the model still uses its tools (check-a-model.md).

The file `tuning.txt` beside `profile.json` has notes on each of these keys for this model.

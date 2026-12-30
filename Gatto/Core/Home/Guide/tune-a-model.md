# Tune a model

The largest gain is to have the whole model on the graphics card. If a part of it runs from system memory, use a smaller quant or a smaller context first. The other changes are small in comparison.

All the keys are in the model's `profile.json` (model-profile.md). Change one key at a time. Then stop the server and start a new session.

## More speed

1. Run `gatto serve start <model>`. The server's output says how many layers are on the card.
2. If not all of them are, take a smaller file of the same model (switch-model.md), or lower `context`. Then set `gpu_layers` to 99, which puts all of them there unless the model has more than 99.
3. Only if a MoE model does not fit on the card: keep `gpu_layers` at 99. Add `"--n-cpu-moe", "8"` to `extra_args`. Raise the number until the model starts. This is usually faster than fewer layers on the card. It puts a part of the model in system memory, so do not use it with a model that fits.
4. If only long prompts are slow, add `"-ub", "1024"` to `extra_args`. It uses more memory.

A model that thinks also takes longer to answer. A lower level is faster (thinking-and-effort.md).

## More context

gatto writes `cache_type_k`, `cache_type_v` and `"-fa"` in `extra_args` itself, for the card it finds: `q8_0` and `"on"` on most cards, `f16` and `"off"` where flash attention is slow. Leave them as they are.

1. Raise `context`, for example from 32768 to 65536. The model's own maximum is the limit.
2. If the server does not start, the memory is not enough. Go back to the last number that worked.

If your profile has neither cache key, set both to `q8_0`, with `"-fa", "on"`. The context then uses about half the memory of `f16`.

## Measure the change

Run `gatto audition <model> --lite` before and after. Its report gives the speed in tokens per second. The same command tells you if the model still uses its tools (check-a-model.md).

The file `tuning.txt` beside `profile.json` has notes on each of these keys for this model.

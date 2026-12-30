# Choose a model

Choose a model whose file fits on the graphics card, with a mark that says it can use tools. The list in `gatto setup` and `gatto model` shows both. gatto computes what fits from this PC's memory and the file's own numbers. It does not recommend a model.

## What "fits" means

A model fits when its file and its context are smaller than the memory gatto can use. On a PC with a graphics card that has its own memory, the list has a word for each place:

- **GPU**: the whole model is on the graphics card. This is the fastest.
- **GPU+RAM**: a part is on the card and the rest is in system memory. This is slower.
- **RAM**: the model runs from system memory. This is the slowest.
- **too big**: it does not fit. Press `a` to show these models too.

On a PC where the graphics chip shares the system memory, the list says only **fits** or **too big**.

## Compare two models that fit

- **params** is the size of the model. In general, a larger model does harder work and answers more slowly.
- **MoE** is a model that reads only a part of itself for each token. The line **reads 3B params/token** gives that part. A smaller number is faster.
- **quant**, for example **Q4_K_M**, is how much the file is compressed. A lower number after the Q is a smaller file that lost more detail.
- **context up to** is the longest conversation the model was made for. gatto can set less, to fit this PC.
- **vision** means the model can look at a picture (pictures.md).

## Which context gatto sets

gatto tries the model's own maximum first, then 131072, 65536, 32768, 16384, 8192 and 4096 tokens. It takes the largest one that lets the whole model stay on the graphics card. If the card cannot hold the model, or there is no card, it takes the largest one that fits in the memory gatto can use. You can change it later (tune-a-model.md).

## Can it use tools?

A model that writes well can still fail to call a tool, and then it cannot work on files. The marks in the list tell you which files were tested (check-a-model.md).

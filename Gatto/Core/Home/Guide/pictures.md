# Pictures

Yes, if the model can see. Copy a picture and press `Alt+V` to paste it in the message, or write the path of the file in your message. gatto sends the picture with it.

## Three ways to show a picture

- `Alt+V` attaches the picture in the clipboard. Your message then shows **[Image #1]**, and you can write about it with that name.
- Write the file's name or path in the message, for example **what is wrong in shot.png?**
- Ask for it. The model can open a picture in your project itself, with `read_file`.

gatto reads PNG, JPEG, GIF and BMP files of up to 20 MB. To remove a picture from a message, delete its **[Image #1]**.

## Which models can see

A model needs a second file, the vision encoder. In the list of `gatto model`, such a model has the word **vision**, and gatto downloads both files. In `profile.json`, the encoder is the key `mmproj` (model-profile.md).

## If gatto says that the model can't see images

gatto did not send your message. Do one of these:

- change to a model that can see (switch-model.md)
- delete the picture from the message and send the text only
- if the encoder file is already on your disk, write its path in `mmproj` and start the model's server again

## What it costs

Each picture uses a part of the context. gatto keeps a copy of a pasted picture with the conversation, in `~\.gatto\blobs\`. gatto cannot make a picture.

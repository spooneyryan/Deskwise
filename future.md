# Future ideas

## Customize the switcher's look

Let the user customize the switcher view: layout, sizes, colors, etc.

## Two switcher views, one quick and one full

Done on 2026-12-19: the quick view, the "Alt+Tab opens" and "Win+Tab opens" settings, and the quick view's
"only the monitor you're working on" option. See the README.

## Audio input and output in the full view

Optionally add an audio input dropdown and an audio output dropdown to the fuller Win+Tab-style view. These would reuse the code from AudioHotkeys, my audio output switcher app (`C:\Users\sledz\source\AudioHotkeys`).

The code worth reusing is `AudioHotkeys/AudioDeviceService.cs`:

- It lists playback and capture devices with `IMMDeviceEnumerator`.
- It sets the default device with `IPolicyConfig`.

It is plain COM interop with no packages, so it would add almost nothing to the exe size.

AudioHotkeys targets .NET 8 and Deskwise targets .NET 10. That doesn't matter for copying this code across.

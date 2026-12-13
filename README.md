<p align="center"><img src="docs/icon.png" width="128" alt=""></p>

<h1 align="center">Two Speakers</h1>

<p align="center">Play your Mac's sound on two Bluetooth speakers at once, in sync.<br>
<a href="#deutsch">Deutsch weiter unten</a></p>

<p align="center"><img src="docs/screenshot-en.png" width="520" alt="Two Speakers with two connected speakers, in sync"></p>

## Why

macOS plays sound on one Bluetooth speaker at a time. A multi-output device in Audio MIDI Setup plays on two, but
every Bluetooth speaker has its own delay, often several hundred milliseconds apart, and you hear an echo.

Two Speakers plays on both speakers and measures that delay with your Mac's microphone: each speaker plays a few
short test tones, and the app delays the faster one by exactly the difference. It works with any two speakers, also
two different models, which can't be paired with each other.

## Install

1. Download `Two Speakers.zip` from [Releases](../../releases/latest), unzip it and move the app to Applications.
2. Connect both speakers to your Mac in the Bluetooth settings.
3. Open Two Speakers and click **Turn On**. Allow the microphone and audio recording when asked.
4. Keep quiet for about 20 seconds while the app syncs the speakers.

Still hear an echo? Move the fine-tuning slider until it's gone. The delay changes every time the speakers
connect, so the app measures again after each start.

Requires macOS 14.2 or later. Tested with two Anker SoundCore 2.

## How it works

- A Core Audio process tap takes the sound of all apps and mutes the Mac itself.
- A private aggregate device drives both speakers, with drift correction against the speaker that reports the lower latency.
- The render callback keeps a ring buffer and plays it on each speaker with its own delay.
- To measure, speaker 1 plays rising chirps and speaker 2 falling ones. The app finds each in the recording by FFT
  cross-correlation and takes the mean over up to five pairs. It only accepts a result when the pairs agree within a millisecond.

The microphone only listens while the app syncs. Nothing leaves your Mac.

## Build

```sh
./build.sh            # build/Two Speakers.app and a zip
./build.sh snapshots  # every screen in German and English, and the app icon
```

Needs Swift 5.10 or later (Xcode or the Command Line Tools).

## Windows

`windows/` holds a port in C# with NAudio. It speaks English and German like the Mac app, but hasn't run on a real Windows PC yet.

## License

[MIT](LICENSE)

---

<a name="deutsch"></a>

## Deutsch

Zwei Boxen spielt den Ton vom Mac auf zwei Bluetooth-Boxen gleichzeitig. Jede Box hat ihre eigene Verzögerung,
deshalb hört man mit zwei Boxen sonst ein Echo. Die App misst den Versatz mit dem Mikrofon des Macs und lässt die
schnellere Box genau so lange warten. Das klappt mit zwei beliebigen Boxen, auch mit zwei verschiedenen Modellen.

<p align="center"><img src="docs/screenshot-de.png" width="520" alt="Zwei Boxen mit zwei verbundenen Boxen, im Takt"></p>

1. `Two Speakers.zip` unter [Releases](../../releases/latest) laden, entpacken und die App in „Programme“ ziehen.
2. Beide Boxen in den Bluetooth-Einstellungen mit dem Mac verbinden.
3. Zwei Boxen öffnen und auf **Einschalten** klicken. Mikrofon und Tonaufnahme erlauben, wenn der Mac fragt.
4. Etwa 20 Sekunden leise sein, solange die App die Boxen abgleicht.

Bleibt ein Echo, den Regler „Feinjustierung“ verschieben, bis es weg ist. Die App braucht macOS 14.2 oder neuer.

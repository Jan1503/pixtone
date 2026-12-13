# PixTone

Host-side sender for a verpixeld audio board. The library does not start FFmpeg and has no UI. The host feeds 48 kHz stereo s16le; this paces it onto UDP.

The board is a second RP2350 with Ethernet, next to the LED panel. Discovery is `GET /status` on TCP 5000 (`kind` must be `verpixeld-audio`, or the status has an `audio` object: an LED wall that also plays sound, such as [verpixeld-receiver](https://github.com/Jan1503/verpixeld-receiver)). Audio is UDP **7779**, not the panel port 7777.

One datagram is 7.5 ms:

| Field | Type |
|-------|------|
| magic | `PTON` |
| sequence | u32 |
| sample index | u32 |
| flags | u16, bit 0 = discontinuity |
| reserved | u16 |
| PCM | 360 frames, s16le stereo |

`VVOL` sets volume 0–100 and mute. The board keeps its own saved level and only applies `VVOL` in RAM. `VTIT` sets a short title. `VCLK` is hour, minute, second in local time. `VPIC` is a wall-preview chunk (160-wide frames use 960-byte pieces so the 2.8" firmware can assemble them; wider frames use 1440). A board that reports `"pic":<port>` in `/status` takes `VPIC` on that port (the 3.5" board: 7780) and keeps PCM alone on 7779. `AudioAnnouncement.PicturePort` is 0 for boards without it. A board that reports `"jpg":1` gets the wall picture as `VJPG` instead: the wall in its real size as a JPEG (quality about 80), in pieces of 1400 bytes (`JpegChunks`: frame, index, count, width, height, total size). That is far less data than raw RGB565 at full size, so the reTerminal and the ESP32-P4 board show the wall sharp. `VPLY` is the host's play state for the panel: state (stopped, playing, paused), flags (can seek, has previous, has next), position and duration in ms. The board answers a panel button with `VKEY` (key, sequence, argument; seek is per mille) to the address and port the last `VPLY` came from, three times with one sequence. `PixToneSender.ReceiveAsync` reads it and `PixToneProtocol.TryParseKey` decodes it. Keys 6–12 are shuffle, repeat, sleep, A/V sync (argument ms + 2000), wall brightness (percent), wall on/off and list select (argument list << 12 | index, with the list generation in byte 8). `VSET` (`SettingsPacket`) carries shuffle, repeat, wall on, radio, audio only, wall visualizer, alarm on, brightness, sleep minutes, A/V sync, and the panel alarm's time and weekdays; byte 13 is the panel's own screen brightness 1–100 when verpixeld dims it with the wall, or 0xFF to leave it to the panel's slider (the panel multiplies its own setting by it). Keys 13–16 are wall visualizer, alarm on/off, alarm time (minutes after midnight) and remember song. With the visualizer flag set the board sends `VSPC` (sequence, count, levels 0–255); `TryParseSpectrum` reads it. `VLST` (`ListPackets`) sends a list (1 favorites, 2 radio, 3 layouts) in pieces of 40 names of 28 bytes, with a generation, the active entry and (byte 10, 0xFF none) the default entry, i.e. the layout verpixeld starts with. `VLSX` (`LongListPackets`) is the same list with names of up to 95 bytes, 12 per datagram, sent next to `VLST` for panels with room for long names; boards that do not know it drop it. `VAPI` (`ApiPacket`) carries the host's web address (e.g. `https://<host>:5001`) for panels that use its API; the small boards drop it. A board that reports `"dup":1` gets every audio packet a second time, `"dupms"` later (default 45 ms, rounded to whole packets, up to 225 ms) and without the discontinuity flag (`PixToneSender.SetRedundant`); on Wi-Fi it fills a lost packet from the copy if it places packets by their sample index. A board that reports `"screen":0` (no screen, e.g. the ESP32 speaker) or `"screen":1` (a small text screen) gets sound, volume, title, clock, play state and settings; `"screen":1` also gets the lists and `VAPI` (the speaker's menu), neither gets `VPIC`/`VJPG` or `VCOV`; without the field it is a full panel (2). `VCOV` is an 80×80 RGB565 cover, or a count of 0 to clear it. The 3.5" firmware draws that cover; the 2.8" firmware scales it to 40×40. The board answers every 100 ms with fill level, underruns and overruns. About once a second a board also sends `VALV` (uptime in seconds) to where the last `VPLY` came from; verpixeld counts any datagram on that socket as a sign of life, so a board whose `/status` answers slowly over Wi-Fi still shows online. `VALR` (`AlertPacket`) is a doorbell ring or a smoke alarm for the full panels, repeated about once a second while it lasts: id u32, kind (0 none, 1 ring, 2 smoke), flags (bit 0 a door camera, bit 1 the door can be opened, bits 2-3 how many cameras, bit 7 quiet: a test without sound), then up to 96 bytes of text. `AudioAnnouncement.Board`, `Link` (`lan` or `wifi`) and `Rssi` say what the panel is and how it is connected. `AudioAnnouncement.Uptime` is the board's `up` from `/status`; verpixeld sends the title and cover again when it drops (the board restarted) or the board comes back after being unreachable, and repeats the title every 15 seconds. Packet *n* is due at the first send plus *n* × 7.5 ms, so a late wakeup does not slow the stream down. `SetTargets` changes the boards of a running stream: one that joins starts in the middle, one that leaves gets nothing more. `Filter` gets every packet right before it is sent, to mix something in without the 4 s the pump has in hand. `PauseClock` freezes that schedule while a movie is paused.

```powershell
dotnet build PixTone.csproj -c Release
```

verpixeld references this project as a sibling (`../pixtone`). Clone it next to `verpixeld` and `pixplane`:

```bash
git clone https://github.com/Jan1503/pixtone.git pixtone
```

## License

MIT. See [LICENSE](LICENSE).

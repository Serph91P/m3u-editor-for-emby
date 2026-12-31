# Synthetic Live TV streams

These one-second clips contain only a solid-color MPEG-2 video track. The
integration test serves black for the renamed channel, red for an ID change,
and blue for the unaffected control. It compares all bytes received via the
plugin's stream copy path. Test execution does not require FFmpeg.

To regenerate, run once for each `color` in `black red blue`:

```sh
ffmpeg -f lavfi -i "color=c=$color:s=32x32:r=25:d=1" -an \
  -c:v mpeg2video -g 12 -f mpegts "$color.mpegts"
```

# Real encoder-generated image assets

Tiny 16x16 images produced by real encoders/tools on the development machine, checked in as
positive fixtures for `ChapterArchiveValidator` structural validation. Every file here is a valid,
decodable image of its format (unlike the hand-built framing-only fixtures in
`test/MangaIngestWithUpscaling.Shared.Tests/Testing/StructuralImageFixtures.cs`).

## Provenance

Generated on 2026-12-21 with:

- ImageMagick 7.1.2-38 Q16-HDRI (`magick`)
- WebP encoder 1.6.0 (`cwebp`, `img2webp`)
- libavif / avifenc 1.4.2 (`avifenc` with aom 3.15.3, rav1e 0.8.1, svt 4.3.0, dav1d 1.5.5)

Exact commands (run in this directory):

```sh
magick -size 16x16 pattern:checkerboard -colors 2 PNG8:real.png
magick real.png -quality 50 -interlace none real-baseline.jpg
magick real.png -quality 50 -interlace JPEG real-progressive.jpg
cwebp -quiet -q 50 real.png -o real.webp
avifenc -q 50 -s 4 real.png real.avif
magick real.png -compress none real.tiff
magick real.png -type palette BMP3:real.bmp
magick real.png -negate frame2.png
img2webp -loop 0 -d 100 real.png frame2.png -o real-animated.webp
rm frame2.png
```

## Files

| File | Format | Size | Notes |
| --- | --- | ---: | --- |
| `real.png` | PNG (8-bit indexed) | 264 B | 16x16 checkerboard with palette |
| `real-baseline.jpg` | Baseline JPEG (SOF0, `FFC0`) | 195 B | grayscale, JFIF |
| `real-progressive.jpg` | Progressive JPEG (SOF2, `FFC2`) | 319 B | grayscale, JFIF |
| `real.webp` | Static WebP (VP8) | 60 B | lossy VP8 chunk |
| `real-animated.webp` | Animated WebP (VP8X/ANIM/ANMF) | 172 B | 2 frames, VP8L nested |
| `real.avif` | AVIF (ISO-BMFF ftyp/meta/mdat) | 310 B | 16x16 YUV444, lossy aom |
| `real.tiff` | TIFF little-endian (II) | 514 B | uncompressed, 15 IFD entries |
| `real.bmp` | BMP Windows 3.x, 1 bpp | 126 B | palette, BITMAPINFOHEADER |

These files are linked into the main test project output by
`test/MangaIngestWithUpscaling.Tests/MangaIngestWithUpscaling.Tests.csproj` (as
`TestAssets/RealImages/...`) in addition to `MangaIngestWithUpscaling.Shared.Tests`.

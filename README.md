# Add Pigments

A Photoshop script for multi-layer alternative printing (gum bichromate, fish glue and similar processes).
It separates the active RGB image into **your own pigments** (CMYK plus any number of extra pigments, for
example a bright red) and creates a new 16-bit **Multichannel** document with one spot channel per pigment,
plus a **Paper** channel. Each pigment channel is meant to become one negative.

The Multichannel document shows on screen what the pigments can reproduce: wherever the pigments can make
a color, the preview matches the original.

Windows only (Photoshop CS6 or later). Nothing to install besides the folder: the program uses the
.NET Framework 4 that comes with Windows.

## Installation

1. Copy the whole **Add Pigments** folder (`AddPigments.exe`, `Add Pigments.jsx`, this file) into
   `C:\Program Files\Adobe\Adobe Photoshop CS6 (64 Bit)\Presets\Scripts`
   (or the same folder of your Photoshop version). Windows asks for administrator rights.
2. Restart Photoshop. The script appears in **File > Scripts > Add Pigments**.

Without installing: **File > Scripts > Browse...** and pick `Add Pigments.jsx` inside the folder.

The first time, Windows SmartScreen or your antivirus may check or ask about `AddPigments.exe`, because it is
not a signed program. Allow it to run.

## Before the first use: scan your pigments

The program needs the color of each pigment and of the paper as RGB values. Get them all from **one scan of
one sheet**:

- Use the same paper, sizing and processing as for a real print. Brush one patch of each pigment at full
  strength (the maximum density you use in a print; if "full" means two coats for you, do two coats).
  Leave an area of bare paper.
- Scan with all automatic corrections off (color, exposure, white point), and keep the same scanner settings
  every time.
- In Photoshop, read each patch with the Eyedropper set to **Sample Size: 11 by 11 Average** (or larger), so
  the grain of the layer is averaged out. Read the bare paper on the same sheet.

## Use

Open the RGB image, then **File > Scripts > Add Pigments**. In the window:

- **Pigments**, in printing order: the first layer at the top; move them with ▲ ▼, remove with ×, add with
  **+ Add pigment** (a new pigment is added above the paper). Enter a name and the scanned RGB values for
  each, or click the color square to pick a color. **Reset to CMYK** brings back Photoshop's standard
  CMYK (U.S. Web Coated (SWOP) v2 solids: Black, Yellow, Magenta, Cyan) and white paper.
- **Use** decides between mixtures that give the same color:
  - *Only where needed*: the pigment is used only for colors the others cannot make (typical for an extra
    pigment such as a bright red);
  - *Balanced*;
  - *Preferred*: the pigment takes over as much as it can.
- **Paper** is always the last row: the scanned color of the bare paper. It cannot be moved or removed.
- **Grays from black only (its tint)**: grays and near-grays are made from the black pigment alone, taking
  its own tint, instead of black plus small amounts of the color pigments to correct it. Small amounts of
  color pigments in light tones shift visibly when layer densities vary from print to print; black alone
  is stable. *Light tones only*: full effect above the lightness threshold (default 60 %), fading out over
  the 20 % below it; *Whole image*: everywhere. *Amount*: how much of the black's tint is accepted.
  Saturated colors (above ~30 % saturation) are not affected. It matters only when your black is not
  neutral: the neutral part of colors is already made from black.
- **Create**. All settings are saved for the next time (only on Create, not on Cancel).

The new document is named after the image plus the extra pigments, for example `Photo+Red` or
`Photo+Red+Orange`; with only Black, Yellow, Magenta and Cyan it is `Photo+0`. (Black, Yellow, Magenta, Cyan,
K, Y, M, C are recognized as the base pigments by name.) The document is not saved: save it where you want.

If part of the image cannot be printed with your pigments, a message says how much (out of gamut); those
colors are made as close as the pigments allow.

## The channels

- One spot channel per pigment, Solidity 0 %, with the pigment's scanned color. Black = full pigment.
- **Paper**: the paper color, full everywhere, so the preview shows the image on the paper tone. It is for
  the preview only; do not print it.

## How the colors are computed

The program computes exactly what Photoshop shows for the spot channels, so the screen preview is the
reference. This was measured in Photoshop CS6 to within 0.01 levels:

- each channel value v goes through Photoshop's spot dot gain curve, D(v) = 1 - (1 - v)^p, where p follows
  from **Edit > Color Settings > Working Spaces > Spot** ("Dot Gain 20%": 50 % becomes 70 %);
- the layers multiply in linear light (sRGB): lin(result) = product of (1 - D(v) (1 - lin(c))), where c is
  the pigment color relative to the paper.

The script reads the Spot setting from your Color Settings and passes it to the program, so the computation
always matches your Photoshop. It does not change your settings. It needs one of the standard values
"Dot Gain 10%" ... "Dot Gain 30%" (all measured; "Dot Gain 20%" is recommended); with a custom curve it stops
and asks you to choose one of them. The RGB working space should be sRGB; with another one the script asks
before continuing, because the preview may differ a little.

Other details:

- Black point: the image black becomes the darkest neutral the base pigments can make together.
- The black pigment (the darkest, most neutral one) is strongly preferred, so the deep shadows follow one
  path: black at full first, then the other pigments.
- The computation runs on a 33 x 33 x 33 color grid and interpolates each pixel, using all processor cores.
  A 10 MP image takes about 2 seconds on an 8-core computer.

Settings file: `%USERPROFILE%\.addpigments\settings.txt`. The line `model photoshop 20` holds the model and
the dot gain used last; `model multiply 20` switches to a simpler model (transparent layers multiplied in RGB
values, no dot gain), in which the Photoshop preview looks about one third less saturated.

## For developers

- `AddPigments.cs` (C# 5, .NET Framework 4, Windows Forms); `build.bat` compiles it with the C# compiler
  included in Windows and fills the `Add Pigments` folder.
- `test\`: `AddPigmentsTest.exe` is the same source built as a console program, with test commands:
  `/test in.tif out.psd`, `/node r g b`, `/model`, `/diff`, `/sat`, `/compare`, `/profile`, `/synth21` and
  `/fit` (measuring how Photoshop mixes two spot channels on a 21 x 21 grid), `/paperdiff`, `/shot`; and
  Photoshop check scripts (`merge3.jsx` merges a Multichannel document into an RGB TIFF the way Photoshop
  shows it, `dotgain.jsx` measures the dot gain curves, `colorsettings.jsx` reads the Color Settings).

## License

Free to use, copy and modify (MIT License, see `LICENSE`). (c) 2026 Dan Pavel.

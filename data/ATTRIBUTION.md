# Dataset sources

Datasets in this directory are downloaded on demand and are not committed. `ItemCatalog` fetches any missing file from the URLs below.

| File | Source | License |
| --- | --- | --- |
| `ao-items.json` | [ao-bin-dumps](https://github.com/ao-data/ao-bin-dumps) `formatted/items.json` | Public game data |
| `ao-world.json` | [ao-bin-dumps](https://github.com/ao-data/ao-bin-dumps) `formatted/world.json` | Public game data |
| `journal-items.json` | [Albion Journal](https://github.com/VAnatoliyV/albion-craft-profit) `items.json` | MIT |
| `recipes.json`, `craftmeta.json`, `journals.json` | AlbionSnipe public AODP-derived dataset feed | Free public data |

Recipe trees, item values, focus and journal metadata in `recipes.json`, `craftmeta.json` and `journals.json` are reused from the AlbionSnipe dataset feed with attribution; its craft formulas were cross-checked against the sources above.

`journal-items.json` supplies item values (`iv`), recipes (`mats`), refined resource values (`resval`) and the marketable id set. It is reused with attribution under the MIT license below.

## Albion Journal MIT notice

MIT License

Copyright (c) VAnatoliyV and contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

## Capture libraries

`NpcapCaptureBackend` uses [SharpPcap](https://github.com/dotpcap/sharppcap) 6.3.0 and
[PacketDotNet](https://github.com/dotpcap/packetdotnet) 1.4.8, both licensed under MIT
(MIT is compatible with this project's GPL-3.0 license). The native Npcap driver is not
bundled; it is installed separately with the user's consent via `installer/Install-Npcap.ps1`.

### SharpPcap and PacketDotNet MIT notice

MIT License

Copyright (c) Tamir Gal, Chris Morgan, Ayoub Kaanich, Noah Potash, Phillip Lemon, Evan Plaice

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

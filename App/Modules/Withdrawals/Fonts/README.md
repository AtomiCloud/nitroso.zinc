Receipt fonts are embedded for consistent rendering in Linux containers.

- NotoSans-Regular.ttf: https://github.com/notofonts/noto-fonts/blob/main/hinted/ttf/NotoSans/NotoSans-Regular.ttf
- NotoSans-Bold.ttf: https://github.com/notofonts/noto-fonts/blob/main/hinted/ttf/NotoSans/NotoSans-Bold.ttf (headings, amounts and labels on the payout receipt; Latin bold is a real face, other scripts simulate bold)
- NotoSansSC.ttf: https://github.com/notofonts/noto-cjk/blob/main/Sans/Variable/TTF/Subset/NotoSansSC-VF.ttf

Both are distributed under the SIL Open Font License in OFL.txt. The CJK
font uses its default TrueType outlines. PDFsharp subsets the embedded fonts.

Devanagari and Tamil name glyphs use the corresponding Noto Sans Regular TTFs:
https://github.com/notofonts/noto-fonts/tree/main/hinted/ttf .

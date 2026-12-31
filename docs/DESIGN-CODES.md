# Design codes in ETABS and SAP2000

The design code of each design type is one field in the single row of the `Program Control` table. Read the table with `read_database`. To change a code, export the table with `mode: ForEditing`, edit the field and import it with `apply_database`.

Neither program says which names it accepts. The description of the field is only "The steel frame design code.", the API cannot list the codes, and a name the program does not know gives no error and no warning. Take the spelling from the lists below, and go by the `mismatches` of `apply_database`, which are read back from the model.

**The codes differ from release to release.** CSI adds new editions and removes old ones. The names below were tried one by one on ETABS 23.3.2 and SAP2000 27.1.0. For another release they show how CSI writes a code name; the edition you need may be missing or written differently. The program shows the codes of the installed release (Design menu, for example Steel Frame Design > View/Revise Preferences), and CSI lists the supported codes of each product on its website.

## ETABS 23.3.2

Names the `Program Control` table takes as written:

- `StlFrmCode`, steel frames: `AISC 360-05`, `AISC 360-10`, `AISC 360-16`, `AISC 360-22`, `AISC ASD 89`, `AISC LRFD 93`, `AS 4100-1998`, `AS 4100:2020`, `BS 5950-2000`, `CSA S16-14`, `CSA S16-19`, `CSA S16-24`, `EN 1993-1-1:2005/A1:2014`, `EN 1993-1-1:2022`, `IS 800:2007`, `Italian NTC 2008`, `Italian NTC 2018`, `KBC 2009`, `KBC 2016`, `KDS 14 31 00 : 2022`, `NZS 3404:1997`, `SP 16.13330.2017`
- `ConcFrmCode`, concrete frames: `ACI 318-08`, `ACI 318-11`, `ACI 318-14`, `ACI 318-19`, `ACI 318-25`, `AS 3600-09`, `AS 3600-2018`, `BS 8110-97`, `CSA A23.3-14`, `CSA A23.3-19`, `CSA A23.3-24`, `EN 1992-1-1:2023`, `Eurocode 2-2004`, `Hong Kong CP 2013`, `IS 456:2000`, `Italian NTC 2008`, `KBC 2009`, `KBC 2016`, `KDS 14 20 00 : 2022`, `Mexican RCDF 2004`, `Mexican RCDF 2017`, `NZS 3101:2006`, `SP 63.13330.2012`, `Singapore CP 65:99`, `TCVN 5574:2012`, `TCVN 5574:2018`, `TS 500-2000`, `TS 500-2000(R2018)`
- `ConcSlbCode`, concrete slabs: `ACI 318-08`, `ACI 318-11`, `ACI 318-14`, `ACI 318-19`, `ACI 318-25`, `AS 3600-09`, `AS 3600-2018`, `BS 8110-97`, `CSA A23.3-14`, `CSA A23.3-19`, `CSA A23.3-24`, `Eurocode 2-2004`, `Hong Kong CP 2013`, `IS 456:2000`, `Italian NTC 2008`, `KDS 14 20 00 : 2022`, `NZS 3101:2006`, `SP 63.13330.2012`, `Singapore CP 65:99`, `TS 500-2000`
- `ShrWallCode`, shear walls: `ACI 318-08`, `ACI 318-11`, `ACI 318-14`, `ACI 318-19`, `ACI 318-25`, `ACI 530-11 Masonry`, `AS 3600-09`, `AS 3600-2018`, `BS 8110-97`, `CSA A23.3-14`, `CSA A23.3-19`, `CSA A23.3-24`, `Eurocode 2-2004`, `Hong Kong CP 2013`, `IS 456:2000`, `KBC 2009`, `KBC 2016`, `KDS 14 20 00 : 2022`, `Mexican RCDF 2004`, `Mexican RCDF 2017`, `NZS 3101:2006`, `SP 63.13330.2012`, `Singapore CP 65:99`, `TS 500-2000`, `TS 500-2000(R2018)`
- `CompBmCode`, composite beams: `AISC 360-05`, `AISC 360-10`, `AISC 360-16`, `AISC 360-22`, `BS 5950-1990`, `CSA S16-14`, `CSA S16-19`, `CSA S16-24`, `Eurocode 4-2004`, `IS 11384:2022`
- `StlJstCode`, steel joists: `SJI-2010`
- `CompColCode`, composite columns: ETABS stores any text here, also one that is no code. Its API takes these names for composite columns: `AISC 360-10`, `AISC 360-16`, `AISC 360-22`, `CSA S16-19`, `CSA S16-24`, `Eurocode 4-2004`, `IS 11384:2022`, `KDS 14 31 00 : 2022`

What ETABS did with any other name, each time without a message:

- It set a code of its own, also where a different code was set before: `AISC 360-16` for steel frames, `ACI 318-19` for concrete frames and shear walls, `ACI 318-14` for slabs, `AISC 360-22` for composite beams. `StlJstCode` kept its value.
- It replaced some names of older editions with a newer edition: `CSA S16-09` became `CSA S16-14`, `CSA A23.3-04` became `CSA A23.3-14`, `Eurocode 3-2005` became `EN 1993-1-1:2005/A1:2014`.

The name of a preferences table is not the name of the code. The table is `Steel Frame Design Preferences - EN 1993-1-1-2005`; the code is `EN 1993-1-1:2005/A1:2014`. ETABS takes neither `EN 1993-1-1-2005` nor `EN 1993-1-1:2005`.

`CurrUnits` in the same row is not the unit setting of the session: it read `kip, in, F` in a model whose present units were kN, m, C, and ETABS did not take an edit of it. Leave it as exported and use `set_present_units` to work in other units.

`Program Control` has no field for the concrete shell design code.

## SAP2000 27.1.0

Names the API call `SetCode` takes as written. The `Program Control` table of SAP2000 was not tried. In ETABS one name is not the same on the two routes (`EN 1993-1-1:2005/A1:2014` in the table, `EN 1993-1-1:2005` in the API), so check the read-back here too.

- `SteelCode`, steel frames: `AASHTO LRFD 2007`, `AASHTO LRFD 2020`, `AISC 360-10`, `AISC 360-16`, `AISC 360-22`, `AISC-ASD89`, `AISC-LRFD93`, `AISC360-05/IBC2006`, `API 4F-2020`, `API RP2A-LRFD 97`, `API RP2A-WSD2000`, `API RP2A-WSD2014`, `AS 4100-1998`, `AS 4100:2020`, `ASCE 10-97`, `BS5950 2000`, `CSA S16-14`, `CSA S16-19`, `CSA S16-24`, `CSA-S16-09`, `Chinese 2010`, `Chinese 2018`, `EN 1993-1-1:2005`, `EN 1993-1-1:2022`, `Indian IS 800:2007`, `Italian NTC 2008`, `Italian NTC 2018`, `Italian UNI 10011`, `KBC 2009`, `KBC 2016`, `KDS 14 31 00 : 2022`, `NZS 3404-1997`, `Norsok N-004 2013`, `SP 16.13330.2011`, `SP 16.13330.2017`
- `ConcCode`, concrete frames: `AASHTO Concrete 07`, `AASHTO LRFD 2012`, `AASHTO LRFD 2014`, `ACI 318-08/IBC2009`, `ACI 318-11`, `ACI 318-14`, `ACI 318-19`, `ACI 350-20`, `AS 3600-09`, `AS 3600-2018`, `BS8110 97`, `CSA A23.3-04`, `CSA A23.3-14`, `CSA A23.3-19`, `CSA A23.3-24`, `Chinese 2010`, `EN 1992-1-1:2023`, `Eurocode 2-2004`, `Hong Kong CP 2013`, `Indian IRC 112-2020`, `Indian IS 456-2000`, `Italian NTC 2008`, `KBC 2009`, `KBC 2016`, `Mexican RCDF 2004`, `Mexican RCDF 2017`, `NZS 3101:2006`, `SP 63.13330.2012`, `Singapore CP 65:99`, `TCVN 5574:2018`, `TS 500-2000`, `TS 500-2000(R2018)`
- `AlumCode`, aluminum frames: `AA 2015`, `AA 2020`, `EN 1999:2007`
- `ColdCode`, cold-formed frames: `AISI-16`, `AISI-ASD96`, `AISI-LRFD96`, `Eurocode 3 1-3 2006`
- `ConcSCode`, by its name the concrete shell code (SAP2000 gives the field no description): `ACI 318-19`, `ACI 350-20`, `Eurocode 2-2004`

The bridge fields (`BridgeCode`, `BridgeSubst`, `BridgeRat`, `BridgeSeism`) were not tried.

The two programs write the same code differently: `BS5950 2000` in SAP2000 is `BS 5950-2000` in ETABS, `AISC-ASD89` is `AISC ASD 89`, `Indian IS 800:2007` is `IS 800:2007`, `NZS 3404-1997` is `NZS 3404:1997`.

## CSI's API help

The API help of both programs lists code names under `SetCode`. Those lists are behind the program. The help of SAP2000 27 names `AA-ASD 2000` and `AA-LRFD 2000` for aluminum, which 27.1.0 rejects, and has no `ACI 318-19`. The help of ETABS 23 names `Chinese 2010` for steel; `SetCode` returns success for it and the code is `AISC 360-16` afterwards.

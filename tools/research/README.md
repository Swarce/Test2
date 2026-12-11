# tools/research

Scripts that derive facts about the game from **your own copy** of it. They read files named by environment
variables and write everything to `build/research/` (git-ignored). Nothing they produce is committed: the
outputs are derived from the game and stay on your machine.

## Setup

```bash
python3 -m venv .venv && .venv/bin/pip install -r tools/research/requirements.txt
```

The same `.venv` (it includes UnityPy) runs the build-time snapshot generators `tools/gen_armor_types.py` and
`tools/gen_weapon_grades.py`; `scripts/build.sh` uses it when it exists (`$PYTHON` overrides it).

Cpp2IL is built from source (https://github.com/SamboyCoding/Cpp2IL, `dotnet build -c Release`); point
`CNR_CPP2IL` at the resulting `Cpp2IL.dll`.

| Variable | Meaning |
| --- | --- |
| `CNR_XAPK` | the game: an `.xapk`, or a folder with `base.apk` + `split_config.arm64_v8a.apk` |
| `CNR_CPP2IL` | path to `Cpp2IL.dll` (only for the `cpp2il` step) |
| `CNR_RESEARCH_OUT` | output folder (default `build/research`) |

## Steps

`tools/research/cnr-research all` runs them in order; each can also be run alone.

| Step | Output | What it does |
| --- | --- | --- |
| `extract` | `game/libil2cpp.so`, `game/global-metadata.dat` | copies the two files out of the APKs |
| `literals` | `literals.json`, `idents.txt` | string literal table and identifier strings of the metadata |
| `types` | `types.txt` | every type with its fields and methods (metadata v31 layouts) |
| `cpp2il` | `cpp2il_dll/` | Cpp2IL dummy DLLs with method addresses (`attributeinjector`) |
| `rva` | `rva.tsv` | `RVA  assembly  Type::Method(params)` for every method (`rvamap/`) |
| `protos` | `protos/all.fds` | protobuf descriptors rebuilt from the generated `*Reflection` static constructors |
| `svcmap` | `svcmap.txt` | each Riovox service method, the API method name it sends and the call helper |
| `endpoints` | `endpoints.json` | `service/method -> response type` table for the server (`scripts/build.sh content`) |

Inspection helpers:

- `dis <name or 0xRVA>`: annotated ARM64 disassembly (string literals, metadata references, call targets).
- `xref <name>`: callers of a method.
- `protodump [file or package]`: rebuilt `.proto` text.
- `conformance [--base URL]`: drives a running server with requests built from the rebuilt schemas and parses
  its replies with them.

## Known results for 18.6.0 (1362)

- 45,924 string literals; 23,786 types; 192,199 methods with addresses.
- 53 of 56 descriptor files rebuild. The three that do not: a test message, `UnityEngine.Android` (no
  protobuf), and the large `Kbe` client file (1,167 chunks; not rebuilt and not needed: the KBE ids come from the runtime
  extraction, research/04).
- 238 service methods mapped; 97 endpoints with a response type taken from the method's own callback type.

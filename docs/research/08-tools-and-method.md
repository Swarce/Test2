# 08 Tools and method

- **Own metadata reader** (Python): literal table, identifiers, v31 table layouts (typeDef 88 bytes,
  method 36, field 12, image 40).
- **Cpp2IL** built from source (.NET 10) with the `attributeinjector` processor: dummy DLLs whose methods
  carry their native address; `rvamap` (AsmResolver) turns them into `RVA  assembly  Type::Method`.
- **capstone** ARM64 disassembly with IL2CPP metadata-usage slots decoded: a slot is either filled by a
  relocation (follow the addend) or holds `(usageType << 29) | (index << 1) | 1`; type 5 is a string literal.
  Page registers set by ADRP are forgotten when overwritten, zero-offset loads are handled.
- **Descriptor rebuild**: collect the literal stored at each index of the base64 chunk array in
  `*Reflection::.cctor`, concatenate, decode as `FileDescriptorProto`.
- **Conformance**: requests built from, and replies parsed with, the rebuilt descriptors (Python), plus a
  C# schema check in the test suite.
- **Downloads**: `gplaydl` for the APKs (identical to the player's XAPK); fast-follow packs only from the
  player's phone.

Everything runs from `tools/research/cnr-research`, reading `CNR_*` variables and writing to
`build/research/`.

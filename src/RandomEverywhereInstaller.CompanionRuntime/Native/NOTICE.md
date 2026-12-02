# SimConnect redistributable

The Windows x64 application distributes the native `SimConnect.dll` unchanged,
under its original filename. Microsoft retains ownership and the applicable MSFS
SDK terms. This file is not covered by the project's source-code license.

The pinned binary was verified on 2026-10-22 as byte-identical to
`SimConnect SDK/lib/SimConnect.dll` in Microsoft Flight Simulator 2024 SDK Core
1.5.3 (version.txt).
No patching, wrapping, signing, or binary rewriting was performed.

- Native PE32+, AMD64 (`0x8664`), 79,360 bytes.
- SHA-256: `bd15e8a094762bbdf32320f549b174340b8f1e58b63624dcc93bc50507e7b619`.
- This copy has no version resource or Authenticode signature. No SDK-version or
  signature claim is made from the binary; SDK provenance above is an external
  file/hash comparison. Compatibility with the simulator is a VM acceptance test.

Official terms: https://docs.flightsimulator.com/html/Introduction/SDK_EULA.htm
Official usage: https://docs.flightsimulator.com/html/Programming_Tools/SimConnect/SimConnect_SDK.htm

The SDK EULA permits development of MSFS add-ons, preserves Microsoft's notices,
and excepts distributable code from its general distribution restriction.
It does not enumerate this DLL in that exception; this notice does not claim
a separate Microsoft redistribution confirmation or relicense the component.

Build output places the DLL next to the worker. The WPF single-file application
embeds that payload and extracts it with its existing hash verification. A selected
SDK DLL in audio storage remains an explicit troubleshooting override. Do not
replace this file during dependency updates without updating provenance and tests.

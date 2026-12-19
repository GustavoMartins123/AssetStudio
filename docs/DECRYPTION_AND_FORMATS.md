# Decryption Scope & Special Formats

AssetStudio focuses on standard Unity containers (`UnityFS`, `UnityArchive`, `UnityRaw`, `UnityWeb`, plain `SerializedFile`, and stored `APK`/`OBB`/`AAB`/`ZIP` archives) plus pure-C# external middleware containers (`FMOD`, `Wwise`, `CRIWARE`). This document clarifies what is supported for encrypted/obfuscated files, how user-supplied profiles work, and how third-party containers and platform layouts are handled.

## 1. Capability Levels

Detection, decryption, parsing, and accurate export are distinct stages:

| Stage | Meaning |
| --- | --- |
| **Detects** | `ProjectScanner` and `FileReader` recognize that a file is not a standard plaintext Unity container and classify it as `Encrypted` or `Other` instead of crashing. |
| **Accepts user profile / key** | A user-supplied declarative JSON profile (`DecryptionProfile`) or custom `IStreamTransformProvider` plugin transforms the byte stream on read. |
| **Opens known variant** | After stream transformation, `FileReader` validates a known Unity signature (`UnityFS`, `UnityWeb`, `UnityRaw`, `UnityArchive`, or valid serialized header) and parses objects. |
| **Exports & edits content accurately** | Decoded textures, audio, meshes, and data assets pass content-level checks (verified in synthetic CI tests for every supported cipher mode), and encrypted UnityFS bundles matched by a reversible declarative `DecryptionProfile` can also be edited, repacked, re-encrypted, and verified byte-for-byte on read-back (`v0.22.0`). |

Running-game key capture (`Decryption Settings → Capture key from game` / CLI `capture-keys`) tests candidate keys and IVs/nonces extracted from process memory **directly against the encrypted bundle headers on disk** across AES-CBC, AES-ECB, AES-CTR, ChaCha20, Rijndael-256-CBC, and repeating XOR — succeeding immediately once validated on disk without waiting for the game to load encrypted bundles into RAM (retaining in-memory bundle dumps as a fallback for custom header masks).

AssetStudio does **not** claim universal automatic decryption of arbitrary modified engines or proprietary anti-tamper schemes.

## 2. User-Supplied Decryption Profiles (JSON)

Declarative profiles let you describe standard stream transforms without writing code.

### Profile locations

- **Windows:** `%LOCALAPPDATA%\AssetStudio\DecryptionProfiles\*.json`
- **Linux:** `~/.local/share/AssetStudio/DecryptionProfiles/*.json`
- **Override data root:** set environment variable `ASSETSTUDIO_DATA_DIR`
- **CLI options:** `--profiles <file|directory>` (repeatable) and `--no-local-profiles`

### Supported algorithms (`algorithm`)

| Value | Description |
| --- | --- |
| `xor` | Repeating-key XOR (`xorKeyHex`, `keyHex`, or `keyUtf8`). |
| `aes-cbc` | AES-CBC (`keyHex`/`keyUtf8`, `ivHex`/`ivUtf8`/`ivFromStreamPrefix`/`ivFromFileNameHash`, `padding`: `none` or `pkcs7`). |
| `aes-ecb` | AES-ECB (`keyHex`/`keyUtf8`, `padding`: `none` or `pkcs7`). |
| `aes-ctr` | AES-CTR (`keyHex`/`keyUtf8`, `ivHex`/`nonceHex`/`ivFromStreamPrefix`, `counterStart`, `counterLittleEndian`). |
| `chacha20` | ChaCha20 stream cipher (`keyHex`, `nonceHex`/`ivFromStreamPrefix`, `counterStart`). |
| `rijndael-cbc` | Rijndael-CBC with configurable block size (`128`, `192`, or `256` bits). |
| `chacha-512b-xor` | 512-byte block stream XOR keyed via Addressables catalog (`catalogPath`) or explicit token (`block512Token`). |
| `none` | Header offset skip (`skipBytes`) without cipher transformation. |

Optional key derivation (`keyDerivation`): `none` (default), `sha256`, `md5`, `pbkdf2-sha1`, `pbkdf2-sha256`, `pbkdf1-sha1` (with `saltHex`/`saltUtf8`, `kdfIterations`, `derivedKeyLength`, and optional `useFileNameAsSalt` / `useFileNameWithoutExtension`).

### Example: single profile JSON

```json
{
  "id": "sample-aes-cbc-profile",
  "description": "Synthetic AES-CBC PKCS7 bundle transform example",
  "enabled": true,
  "algorithm": "aes-cbc",
  "fileNamePattern": "*.enc;*.bundle",
  "skipBytes": 0,
  "keyHex": "00112233445566778899AABBCCDDEEFF00112233445566778899AABBCCDDEEFF",
  "ivHex": "0102030405060708090A0B0C0D0E0F10",
  "padding": "pkcs7",
  "validateUnityHeader": true
}
```

### Example: multi-profile collection JSON

```json
{
  "profiles": [
    {
      "id": "header-skip-example",
      "algorithm": "none",
      "fileNamePattern": "*.ab",
      "magicHex": "504B4844",
      "skipBytes": 16,
      "validateUnityHeader": true
    },
    {
      "id": "xor-header-example",
      "algorithm": "xor",
      "fileNamePattern": "*.dat",
      "xorKeyHex": "A55A",
      "rangeStart": 0,
      "rangeLength": 256,
      "validateUnityHeader": true
    }
  ]
}
```

### Custom C# stream-transform plugins

Advanced users can place managed `.dll` plugins implementing `AssetStudio.IStreamTransformProvider` in `<UserData>/Plugins/Decryption/` or `<AppDir>/Plugins/Decryption/`.

> Keep personal keys and custom profiles local — never commit proprietary keys or game data into public repositories or attach them to public bug reports.

## 3. Third-Party Middleware Containers, Key Profiles & Platform Layouts

| Format / Platform | Status | Notes |
| --- | --- | --- |
| **FMOD Studio (`.bank`, `.fsb`)** | Supported (pure-C# streaming + user key profiles) | Inspects events/streams and decodes PCM, IMA-ADPCM, FADPCM, GCADPCM (`.wav`) and Vorbis (`.ogg`). Encrypted `.bank`/`.fsb` banks accept user-supplied XOR keys via `--key-profile`, `--fmod-key`, and `--fmod-xor-mode` (`auto`, `plain`, `bitreverse`, `bitreversedata`), failing closed on wrong keys. |
| **Wwise (`.bnk`, `.wem`)** | Supported (pure-C# streaming) | Inspects banks/events and decodes PCM, IEEE-Float, IMA-ADPCM, Vorbis, Wwise Opus (`0x3039`/`0x3040`/`0x3041`), and Wwise XMA/XMA2 (`0x0165`/`0x0166`) directly to PCM16 `.wav` (`--decode-audio`) or exports raw `.opus`/`.xma` payloads, failing closed on corrupt packets. |
| **CRIWARE (`.acb`, `.awb`, `.hca`, `.cpk`, `.usm`)** | Supported (pure-C# streaming + user key profiles) | Decodes ADX v3/v4 and HCA (`.wav`) with user-supplied Type 1 / Type 56 + 16-bit subKey profiles (`--key-profile`, `--key`, `--hca-subkey`, CRC-16 verified); inspects/extracts `.cpk` archives with CRI LCG XOR `@UTF` decryption, streaming CRILAYLA decompression, optional content XOR key, and strict path-traversal/symlink guards; demuxes `.usm` Sofdec tracks and decodes `@SFA` audio (including encrypted HCA). |
| **Nintendo Switch swizzled textures** | Supported (Tegra X1 block-linear) | Standard block-linear formats (RGBA32, BGRA32, RGBA64/Half/Float, BC1–BC7, ASTC 4x4–12x12) and mip chains are deswizzled; unknown platform blobs fail cleanly with diagnostics. |
| **Tuanjie (`2022.3.*t*`), Unity `6000.7` & `7000.0.0a22`** | Supported (validated fixtures) | Standard Tuanjie 1.0–1.11.2+ (incl. ACL & Virtual Geometry), Unity `6000.7.1f1` (format 26, `tthm` v33, UnityFS v9, IL2CPP v112), and Unity `7000.0.0a22` (format 28, SharedTypeTrees, UnityFS v9, IL2CPP v112) are validated; encrypted UnityCN bundles still require a user-supplied key/adapter. |

### External middleware key profile JSON (`--key-profile`)

Pass `--key-profile <path.json>` to `middleware-scan`, `middleware-inspect`, `middleware-export`, or `middleware-demux` (or configure profiles in the GUI) to supply scoped or global keys for CRIWARE HCA and FMOD FSB5/`.bank`:

```json
{
  "schemaVersion": 1,
  "criwareHcaKeys": [
    {
      "name": "sample-hca-bank",
      "pattern": "*bgm*.acb",
      "keyCode": "0x0123456789ABCDEF",
      "subKey": "0x1234",
      "cipherType": 56
    }
  ],
  "fmodFsbKeys": [
    {
      "name": "sample-fmod-bank",
      "pattern": "*.bank",
      "fsbKey": "example-key-or-hex:00112233",
      "cipherMode": "Auto"
    }
  ]
}
```

Valid `cipherMode` values are `Auto`, `BitReversedKeyXor`, `PlainXor`, and `BitReversedDataXor`. AssetStudio does not crack unknown middleware keys automatically; a wrong or missing key fails closed with an explicit diagnostic.

## 4. Interpreting Load & Parsing Diagnostics

When a file fails to open or export, check the diagnostic category before assuming a bug:

1. **Encrypted / profile mismatch:** `scan` classifies the file as `Encrypted`, or a profile with `validateUnityHeader: true` rejects the decrypted header because the key, IV, padding, or `skipBytes` offset does not match.
2. **Missing external data:** objects load, but export/preview logs `MissingStreamedResource` or `MissingAssembly` — this means companion `.resS`/`.resource`, external `.assets`, or `Managed` assemblies are missing (not a decryption error).
3. **Unknown or unsupported format:** `scan` classifies non-Unity files as `Other` (use `middleware-scan` / `middleware-inspect` for FMOD `.bank`/`.fsb`, Wwise `.bnk`/`.wem`, or CRIWARE `.acb`/`.awb`/`.hca`/`.cpk`/`.usm` containers).
4. **Parsing / truncated file failure:** header validates as Unity, but reading an object throws `EndOfStreamException` or `InvalidDataException`, indicating a truncated file, unsupported Unity format version, or modified TypeTree/class layout.

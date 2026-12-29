# PBEmote-CustomTools (`PBEmoteStudio`)

> **Unified i3Engine 3.123 / 3.126 Custom Emote Studio, Binary Codec Suite & Real-Time 3D Skinned Motion Previewer for Point Blank**

**Stack:** `.NET 8.0 Windows (WPF)` • **NuGet Dependencies:** `0 (Pure C#)` • **License:** [Non-Commercial Source-Available v1.0](LICENSE) • **Author:** [0xdeadcodes](https://github.com/0xdeadcodes)

**PBEmoteStudio** adalah aplikasi desktop **C# (.NET 8 WPF)** serba guna tanpa dependensi NuGet eksternal yang menyatukan seluruh pipeline reverse-engineering dan pembuatan **Custom Emote 3D Point Blank (i3Engine)** — mulai dari pembacaan/penulisan biner *byte-exact*, pratinjau 3D karakter *skinned* asli (`SWAT_Male` & `SWAT_Female`), sinkronisasi audio WAV + waveform timeline, jembatan live ke **Blender**, hingga deploy aman ke folder `Custom\`.

---

## Fitur Utama

### 1. Real-Time 3D Skinned Character Viewport (WPF Direct3D)
* **Native 3D Character Loading:** Membaca langsung skeleton **63 tulang `BMA2`** + `InvBindMatrix` dan seluruh submesh 3rd-person (`VA30` / `IIA2` / `GEO2`, termasuk bone indices & blend weights) langsung dari `Pack\Chara_SWAT_Male.i3Pack` & `Pack\Chara_SWAT_Female.i3Pack`.
* **Linear Blend Skinning Real-Time:** Deformasi mesh 3D pada 30 FPS di ruang koordinat asli **Right-Handed Z-Up** (`+X` Right, `+Y` Forward, `+Z` Up).
* **Dual-Rig Switcher:** Beralih instan antara **`SWAT Male`** dan **`SWAT Female`** di header bar.
* **Skeleton & X-Ray Overlay:** Toggle HUD cepat untuk `3D Mesh`, `Skeleton` (43 tulang emote), `63 Bones`, `X-Ray`, `Grid` + gizmo XYZ, dan `Reset Cam` (Orbit LMB / Pan RMB-MMB / Zoom Wheel).
* **Custom Prop & Particle FX Preview:** Mendukung pratinjau prop 3D gitar, efek konser RGB, serta **multi-particle 3D FX** langsung dari file `.i3s` (`SGI1`/`PIV2`/`PTC3`) seperti burst hati, sparkle/star, panah Cupid, dan ring hati berputar yang tersinkron dengan timeline.

### 2. Full Binary Codec Suite (SHA-256 Byte-Exact Verified)
Seluruh codec ditulis murni dalam C# dan dilengkapi tombol **`Verify Round-Trip`** bawaan yang memverifikasi seluruh file asli & modifikasi cocok 100% secara SHA-256:

| Format / File | Codec C# | Kemampuan |
|---|---|---|
| `Chara_*_Emote.i3AnimPack` (**APF3 v1**) | `Core/Apf3Codec.cs` | Parse/rebuild animasi **43 tulang maupun 63 tulang penuh** (termasuk `L/R Twist1–4`, `L/R Ring1–3`, `L/R Little1–3`), deduplikasi shared pool (`Vec3f`/`Quat4f`), interpolasi `LINEAR`/`SLERP`, export/inject JSON Blender (Jalur A replace & Jalur B add-new), auto-retarget **Male → Female Root Z (`×1.0484`)**. |
| `SWAT_*_Emote.I3CHR` (**I3R2 v1.9**) | `Core/I3ChrCodec.cs` | Parse/rebuild `i3AIContext`, `i3AIState`, `i3TimeSequence`, `i3TimeSequenceInfo`, dan trailing `SND1` 52B; edit durasi & sound/effect trigger (`EditEmote`) atau tambah slot emote baru (`AddEmote`). |
| `Effect/H/*.i3s` (**SGI1 / PTC3 / PIV2**) | `Core/I3EffectCodec.cs` | Parser, validator header `SGI1` 41-byte, dan builder template efek partikel `.i3s` dengan layout `PIV2` akurat (`+0x008 = Emitter Duration`, `+0x00C = Particle Life`, pool `MaxCount`, `ScaleCurve`, `BaseSize +0xD0`) + byte-exact round-trip verification & deploy aman ke `Custom\Pack\Effect_High.i3Pack`. |
| `*.i3Pack` (**PFN3**) | `Core/I3PackCodec.cs` | Read/write archive PFN3, dekripsi/enkripsi 16-kasus cipher dengan keytable otomatis, extract/replace/add file pada `Sound_Emotion_part0/1.i3Pack`, `Sound.i3Pack`, `Effect_High.i3Pack`, dan `Script.i3Pack`. |
| `Emotion.RSC` (**RSCF / RSC1**) | `Core/I3PackCodec.cs` | Parser & writer tabel registrasi audio emote (`Sound\Emotion\*.wav`) di dalam `Sound.i3Pack`. |
| `Emotion.Pef` (**I3R2 Registry**) | `Core/I3PackCodec.cs` | Membaca `ItemID`, `LinkedToCharaAI`, `PlayTime`, serta mengedit `PlayTime` langsung di `Script.i3Pack` dengan auto-re-encrypt. |
| `SWAT_*.I3S` (**BMA2 / VA30 / IIA2**) | `Core/I3SkeletonAndMesh.cs` | Ekstraksi skeleton 63 tulang & mesh 3D karakter langsung dari pack klien. |

### 3. Synchronized Audio Playback & Waveform Timeline
* **Pure WinMM PCM Player (`Core/WavAudioPlayer.cs`):** Memutar audio `.wav` (PCM 8-bit, 16-bit, dan 24-bit, Mono/Stereo) langsung dari memori dengan seek presisi sesuai playhead timeline, kontrol volume, mute, loop, dan kecepatan `0.25x` – `2.00x`.
* **Interactive Waveform Canvas:** Menampilkan bentuk gelombang audio beserta *start time* relatif terhadap durasi animasi; klik di mana saja untuk scrub frame + audio secara sinkron.
* **1-Click Custom WAV Injection:** Tombol **`Load Custom WAV...`** otomatis memvalidasi header RIFF PCM, menyuntikkan WAV verbatim (tanpa kompresi ulang) ke `Sound_Emotion_part0/1.i3Pack`, dan mendaftarkannya ke `Emotion.RSC`.

### 4. Blender Live Socket Bridge, Mocap Retargeting & 63-Track Upgrade Pipeline
* **Live Socket (`127.0.0.1:9876`, `Core/BlenderBridge.cs`):**
  * **`Ping Blender`** — Cek koneksi addon socket Blender.
  * **`Send Selected Emote + 43-Bone Rig → Blender`** — Export skeleton JSON & animasi JSON (UTF-8 tanpa BOM) lalu membangun rig asli 43 tulang `PB_SWAT_Male_Rig` / `PB_SWAT_Female_Rig` langsung di scene Blender.
  * **`Pull Edited Animation ← Live Blender`** — Menarik hasil Action 30 FPS dari Blender dan memperbarui preview 3D secara langsung.
* **Mocap Retargeting (`Scripts/retarget_mocap_to_pb.py` + `Scripts/pb_mocap_bone_map.json`):** Retarget `.glb`/`.gltf` (`vid2anim` DWPose WholeBody) atau `.bvh` ke rig PB dengan kalibrasi T-Pose → Combat A-Pose 2-sumbu, 2-bone Leg IK anti-foot-sliding, Floor Safety Guard (`MIN_TOE_Z >= 0.0002 m`), serta loop seam smoothing.
* **63-Track Motion Upgrade (`Scripts/upgrade_63track_pb.py`):** Meningkatkan animasi 43-track menjadi **63-track penuh** agar deformasi LOD0/third-person jauh lebih luwes dan tidak kaku:
  * Mengaktifkan `Spine2` (distribusi 30/35/35 tanpa mengubah orientasi rantai bahu/kepala), dorsifleksi aktif `L/R Toe`, dan *scapular glide* translasi aktif `L/R Clavicle`.
  * Menambahkan `L/R Twist1–4` dari *swing-twist decomposition* `Forearm + Hand` untuk mencegah puntiran lengan bawah kaku.
  * Menambahkan `L/R Ring1–3` & `L/R Little1–3` dari data jari DWPose `.glb` (atau warisan lembut `Middle1–3`), lengkap dengan retarget Female `Root Z × 1.0484` + floor guard FK.
* Script pendamping Blender disertakan lengkap di folder [`Scripts/`](Scripts/).

### 5. Safe `Custom\` Overlay & Non-Destructive Deploy
* **`Custom\` Priority Loader:** Saat memuat aset dari folder game, PBEmoteStudio otomatis memprioritaskan file override di `<GameDir>\Custom\...` dan fallback ke file asli klien jika belum dioverride.
* **`Deploy to Custom\`:** Menulis hanya file yang dimodifikasi ke `<GameDir>\Custom\...` (kompatibel dengan DLL Asset Redirection / `ClientProxy`) sehingga **file asli klien 100% aman dan tidak pernah tertimpa**.

---

## Struktur Proyek

```text
PBEmote-CustomTools/
├── App.xaml                          # Tema Dark Tactical Studio & resource styles WPF
├── App.xaml.cs                       # Entry point aplikasi WPF
├── PBEmoteStudio.csproj              # Proyek .NET 8 Windows WPF (0 external NuGet)
├── Core/
│   ├── Apf3Codec.cs                  # Codec biner APF3 v1 (.i3AnimPack) + JSON I/O + retarget
│   ├── BlenderBridge.cs              # Export skeleton JSON & klien TCP socket Blender (:9876)
│   ├── I3ChrCodec.cs                 # Codec biner I3R2 v1.9 (.I3CHR) + EditEmote / AddEmote
│   ├── I3EffectCodec.cs              # Codec & builder efek partikel .i3s (SGI1 / PTC3 / PIV2)
│   ├── I3PackCodec.cs                # Codec PFN3 (.i3Pack) + cipher + Emotion.RSC + Emotion.pef
│   ├── I3SkeletonAndMesh.cs          # Ekstraktor skeleton 63 tulang BMA2 & mesh 3D VA30/IIA2
│   └── WavAudioPlayer.cs             # Player audio WinMM waveOut (8/16/24-bit PCM) + waveform
├── Rendering/
│   └── EmoteViewportController.cs    # Viewport 3D WPF + LBS + Skeleton + Multi-Particle FX
├── UI/
│   ├── MainWindow.xaml               # Layout 3 kolom (Explorer, 3D Viewport + Timeline, 4 Tab)
│   └── MainWindow.xaml.cs            # Logic UI, playback loop, FX binding, pack manager, deploy
├── Scripts/
│   ├── build_pb_rig_blender.py       # Script Blender 4.x/5.x builder 43/63-bone & JSON I/O
│   ├── pb_mocap_bone_map.json        # Pemetaan 43 tulang PB untuk vid2anim GLB / Mixamo / BVH
│   ├── retarget_mocap_to_pb.py       # Retargeter mocap GLB/BVH -> PB + IK anti-foot-slide
│   ├── run_mocap_retarget.ps1        # Wrapper PowerShell CLI untuk pipeline mocap retarget
│   └── upgrade_63track_pb.py         # Upgrader 43-track -> 63-track (Twist1-4, Ring/Little, Spine2/Toe/Clav)
├── LICENSE                           # Non-Commercial Source-Available License (v1.0)
└── README.md
```

---

## Persyaratan Sistem

* **OS:** Windows 10 / Windows 11 (x64)
* **SDK (untuk build dari source):** .NET 8.0 SDK (`net8.0-windows`)
* **Client Game:** Instalasi klien Point Blank 3.123 / 3.126 (untuk memuat aset `Chara\*_Emote.*` dan `Pack\*.i3Pack`)
* **Opsional (untuk editing animasi 3D):** Blender 4.x / 5.x + Python script `Scripts/build_pb_rig_blender.py`

---

## Cara Build & Menjalankan

### Build via CLI (PowerShell / Git Bash)
```bash
git clone https://github.com/0xdeadcodes/PBEmote-CustomTools.git
cd PBEmote-CustomTools
dotnet build -c Release
```

Executable hasil kompilasi akan tersedia di:
```text
bin/Release/net8.0-windows/PBEmoteStudio.exe
```

### Menjalankan Aplikasi
1. Jalankan `PBEmoteStudio.exe`.
2. Di bilah atas **`GAME DIR`**, arahkan ke folder root klien Point Blank kamu (contoh: `D:\PointBlank Lotus`), lalu klik **`Reload Assets`**.
3. Klik **`Verify Round-Trip`** terlebih dahulu untuk memastikan seluruh codec (`APF3`, `I3CHR`, `Sound_Emotion_part0/1.i3Pack`, `Sound.i3Pack`, `Emotion.RSC`) lolos **8/8 PASS**.

---

## Panduan Alur Kerja Custom Emote

### Konvensi Frame & Sinkronisasi Durasi Wajib
Point Blank tidak memiliki batas maksimal durasi emote yang di-hardcode di engine, namun **ketiga nilai durasi wajib sinkron** agar kamera `CGameCamera_Emote` tidak memotong animasi di tengah jalan:

| Lapisan | Rumus / Field | Contoh 20.0 Detik |
|---|---|---|
| **Blender / APF3** (`Chara_*_Emote.i3AnimPack`) | `frames = (duration * 30) + 1` @ 30 FPS | `601` frame (`1..601`) = `20.0000s` |
| **I3CHR** (`SWAT_Male/Female_Emote.I3CHR`) | `I3CHR Duration (s)` & `Sound Dur (s)` | `20.0s` (pada Male & Female) |
| **Emotion.pef** (`Script.i3Pack`) | `PlayTime` (`i3RegREAL32`) | `20.0s` |
| **Audio** (`Sound_Emotion_part*.i3Pack`) | RIFF PCM WAV (`16-bit`, `44100 Hz`, Stereo) | `~20.0s` |

### Jalur A — Replace Emote Bawaan (Tercepat)
1. Pilih emote bawaan yang sudah memiliki sound node (misalnya `Salsa Dance` atau `Shuffling`).
2. Di tab **`Blender / APF3`**, klik **`Send Selected Emote + 43-Bone Rig → Blender`** (atau export JSON manual).
3. Edit animasi pada rig asli **43 tulang** di Blender (jangan mengubah nama/hierarki tulang), lalu klik **`Pull Edited Animation ← Live Blender`** atau **`Inject Edited JSON → Replace Current (Jalur A)`**.
4. Switch ke **`SWAT Female`**, pastikan **`Auto-retarget Male → Female Root Z (×1.0484)`** tercentang, lalu inject JSON yang sama.
5. Di tab **`Inspector`**, klik **`Load Custom WAV...`**, samakan `I3CHR Duration`, `PEF PlayTime`, dan `Sound Dur`, lalu klik **`Apply to Emote`** (pada Male & Female).
6. Klik **`Deploy to Custom\`**.

### Jalur B — Tambah Slot Emote Baru (Tanpa Menimpa Emote Bawaan)
1. Gunakan tombol **`Inject Edited JSON → Add New Slot (Jalur B)`** pada **SWAT Male** dan **SWAT Female**.
2. Pasang audio custom melalui **`Load Custom WAV...`** dan **`Apply to Emote`** untuk kedua rig.
3. Daftarkan entri baru (mis. `ItemID 4120018`, `LinkedToCharaAI`, `PlayTime`) ke `Emotion.Pef` (`Script.i3Pack` melalui tab **`i3Pack / RSC`**), tambahkan teks tampilan di `Locale_*_String.i3Pack`, serta daftarkan `ItemID` terkait ke database server private kamu.
4. Klik **`Deploy to Custom\`**.

---

## Catatan Teknis Penting

* **PFN3 Keytable:** `I3PackCodec.LoadKeyTable()` secara otomatis memuat keytable dari cache `pfn3_keytable.bin` atau mengekstraknya dari binary klien unpacked bila tersedia.
* **Konflik Port Blender (`127.0.0.1:9876`):** `BlenderBridge` memakai koneksi TCP *short-lived* (kirim 1 perintah JSON lalu langsung tutup socket). Jika kamu menggunakan addon socket/MCP lain di port `9876`, pastikan tidak mengirim dua request bersamaan.
* **Format Koordinat:** BMA2 & APF3 bersifat **Right-Handed Z-Up** (identik dengan Z-Up native Blender) dengan matriks row-major `M_bl = M_i3^T` dan quaternion `xyzw → Quaternion((w, x, y, z))` tanpa axis flip.
* **Script Blender:** Letakkan `Scripts/build_pb_rig_blender.py` di `<GameDir>\_work\emote_phase1\build_pb_rig_blender.py` jika ingin memakai tombol **Send/Pull Live Blender** langsung dari UI.

---

## Lisensi & Aturan Penggunaan

Proyek ini dirilis di bawah **[PBEmote-CustomTools Non-Commercial Source-Available License (v1.0)](LICENSE)**.

Ringkasan singkat (baca file [`LICENSE`](LICENSE) untuk ketentuan lengkap):
* **Diperbolehkan:** Menggunakan, mempelajari, mengompilasi, memodifikasi, dan membagikan fork untuk keperluan **pribadi, edukasi, riset, dan modding komunitas non-komersial** dengan mencantumkan kredit asli.
* **DILARANG KERAS:**
  * Menjual, memperjualbelikan ulang, menyewakan, atau mengkomersialkan source code, binary, maupun turunannya dalam bentuk apa pun.
  * Memonetisasi melalui paywall, VIP pack berbayar, repack berbayar, atau layanan komersial tanpa izin tertulis dari pembuat.
  * Menghapus atau mengubah kredit pembuat asli (`0xdeadcodes`) dan file `LICENSE`.

---

## Kredit

* **Author & Developer:** [0xdeadcodes](https://github.com/0xdeadcodes)
* **Disclaimer:** *Point Blank* dan *i3Engine* adalah merek dagang milik Zepetto Co. Repository ini tidak menyertakan file aset game berhak cipta apa pun.

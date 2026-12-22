# AudioNovelify — User Guide / Hướng dẫn sử dụng

Audience: end users of the AudioNovelify desktop studio (Uno Platform, Windows).
This guide covers installation, API-key setup, first project, and exports.
Tài liệu này dành cho người dùng cuối của AudioNovelify (Uno Platform, Windows): cài đặt, cấu hình khóa API, tạo dự án đầu tiên và xuất file.

---

## 1. Installation / Cài đặt

**EN**
1. Get the release archive `AudioNovelify-<date>.zip` (built by `scripts\build-release.ps1`) or run from source:
   `dotnet run --project src\AudioNovelify.Uno\AudioNovelify.Uno.csproj -f net10.0-desktop`
2. If you use the published folder (`publish\AudioNovelify\`), keep the whole folder together — the app is framework-dependent and needs the **.NET 10 Desktop Runtime** installed.
3. Launch `AudioNovelify.exe`. On first start the app shows an empty Projects page with a **Create First Project** button.

> Note: some locked-down environments hit a DLL-init failure (0xC0000142) when the .exe is started from a non-interactive shell. Double-clicking from Explorer, or `dotnet AudioNovelify.Uno.dll` from the publish folder, is the reliable path.

**VI**
1. Lấy file nén phát hành `AudioNovelify-<ngày>.zip` (do `scripts\build-release.ps1` tạo) hoặc chạy từ mã nguồn:
   `dotnet run --project src\AudioNovelify.Uno\AudioNovelify.Uno.csproj -f net10.0-desktop`
2. Nếu dùng thư mục publish (`publish\AudioNovelify\`), giữ nguyên cả thư mục — ứng dụng phụ thuộc **.NET 10 Desktop Runtime**, hãy cài runtime này trước.
3. Chạy `AudioNovelify.exe`. Lần đầu mở, ứng dụng hiện trang Projects trống với nút **Create First Project**.

> Lưu ý: một số môi trường bị khóa có thể lỗi khởi tạo DLL (0xC0000142) khi chạy .exe từ shell không tương tác. Click đôi từ Explorer, hoặc chạy `dotnet AudioNovelify.Uno.dll` từ thư mục publish là cách chắc chắn nhất.

---

## 2. API keys and Setup / Khóa API và màn hình Setup

Open the **Setup** page from the global navigation. Three providers are configured there; all secret fields are saved **DPAPI-protected** (Windows user-scoped encryption — keys are unreadable by other Windows accounts on the same machine). Keys never leave your machine except to the provider they belong to.

Mở trang **Setup** từ thanh điều hướng toàn cục. Ba nhóm nhà cung cấp được cấu hình ở đây; mọi trường bí mật đều được lưu **bảo vệ bằng DPAPI** (mã hóa theo tài khoản Windows — tài khoản khác không đọc được). Khóa không rời máy bạn, ngoại trừ gửi tới nhà cung cấp mà khóa đó thuộc về.

### Which keys, for what / Khóa nào dùng cho việc gì

| Purpose / Mục đích | Provider | Where in Setup | Key you paste |
|---|---|---|---|
| TTS / voices (giọng đọc) | **ElevenLabs** (recommended) or any OpenAI-compatible TTS | TTS section: provider, Base URL, **API Key**, model, voice | `sk_...` (ElevenLabs) or your OpenAI-compatible key |
| Scene images (ảnh cảnh) | **Google Gemini** (or local ComfyUI) | Image section: provider `gemini`, **Google API Key** | Google AI Studio key (`AIza...`) |
| Script annotation / review / translation (chú thích kịch bản) | Any **OpenAI-compatible LLM** (OpenAI, LM Studio `http://localhost:1234/v1`, etc.) | LLM section: provider, Base URL, **API Key**, model | Your provider's key; local servers can use any placeholder like `local` |

- **ElevenLabs defaults**: Base URL `https://api.elevenlabs.io/v1`, model `eleven_multilingual_v2`.
- **Local LLM example (LM Studio)**: Base URL `http://localhost:1234/v1`, key `local`, model = the loaded model name.
- After pasting keys press **Save**, then **Test TTS Connection** for the TTS block. A green status means the cloud TTS endpoint answered.
- **DPAPI note**: the config file lives at `%LocalAppData%\AudioNovelify\config.json`. Secret values are stored as `dpapi:<base64>` ciphertext. You cannot meaningfully edit them by hand, and copying the config to another user/account will not decrypt.

- **ElevenLabs mặc định**: Base URL `https://api.elevenlabs.io/v1`, model `eleven_multilingual_v2`.
- **LLM cục bộ (LM Studio)**: Base URL `http://localhost:1234/v1`, khóa `local`, model = tên model đang nạp.
- Sau khi dán khóa, nhấn **Save**, rồi **Test TTS Connection** cho khối TTS. Trạng thái xanh nghĩa là endpoint TTS đã phản hồi.
- **Ghi chú DPAPI**: file cấu hình nằm ở `%LocalAppData%\AudioNovelify\config.json`. Giá trị bí mật lưu dạng `dpapi:<base64>`. Không thể chỉnh sửa có ý nghĩa bằng tay, và sao chép cấu hình sang tài khoản khác sẽ không giải mã được.

---

## 3. First project / Dự án đầu tiên

**EN**
1. On the Projects page click **Create First Project** (or **+ New** once projects exist).
2. The project workspace nav shows: **Script → Characters & Voices → Voice Designer → Editor → Result → Episode**, plus Library entries **Dataset**, **Training**, **Setup**.
3. Go to **Script** and import/paste your novel text; it is split into chunks.
4. Go to **Characters & Voices** to define characters and assign voices (A/B audition and take history are available here).
5. Go to **Editor** to render chunks to speech; the badge on the Editor item shows rendered/total.

**VI**
1. Ở trang Projects nhấn **Create First Project** (hoặc **+ New** khi đã có dự án).
2. Điều hướng dự án gồm: **Script → Characters & Voices → Voice Designer → Editor → Result → Episode**, cùng các mục **Dataset**, **Training**, **Setup**.
3. Vào **Script**, nhập/dán văn thuyết; hệ thống chia thành các đoạn (chunks).
4. Vào **Characters & Voices** để tạo nhân vật và gán giọng (có thử nghiệm A/B và lịch sử lần thu).
5. Vào **Editor** để kết xuất từng đoạn thành giọng nói; nhãn trên Editor hiển thị số đoạn đã kết xuất/tổng số.

### Template demo / Mẫu demo

**EN** — The Infrastructure layer ships script **Templates** (`src\AudioNovelify.Infrastructure\Templates`). If the template gallery appears in your build, load a template project to see the full pipeline with sample text before importing your own novel.
**VI** — Lớp Infrastructure có các **Mẫu** (Templates) kịch bản (`src\AudioNovelify.Infrastructure\Templates`). Nếu bản dựng của bạn có thư viện mẫu, hãy nạp một dự án mẫu để xem toàn bộ quy trình với văn bản ví dụ trước khi nhập truyện của bạn.

---

## 4. Episode one-click /_episode một chạm_

**EN** — The **Episode** page runs the one-click episode pipeline (annotation → voices → render → mix → export metadata) for the active project. Trigger it from the Episode nav item and watch progress; the run reuses the voices assigned in Characters & Voices and any scene images produced by the image stage.
**VI** — Trang **Episode** chạy quy trình một chạm cho dự án đang mở (chú thích → giọng → kết xuất → hòa âm → siêu dữ liệu). Kích hoạt từ mục Episode trong thanh điều hướng và theo dõi tiến trình; quy trình dùng lại giọng đã gán ở Characters & Voices và ảnh cảnh do khối ảnh tạo ra.

---

## 5. BGM library / Thư viện nhạc nền

**EN**
1. The sound stage includes a mood library (`MoodLibrary` + seed library). Point the app at a BGM folder in Setup (`BgmLibraryDir`) or leave it empty to use the default under `%LocalAppData%\AudioNovelify`.
2. Drop your background music files (e.g. `.mp3`, `.wav`) into that folder; they become selectable moods for the mix.
3. Ducking envelopes are applied automatically so dialogue stays audible under music.

**VI**
1. Khối âm thanh kèm thư viện cảm xúc (`MoodLibrary` + thư viện hạt giống). Trỏ ứng dụng tới thư mục nhạc nền trong Setup (`BgmLibraryDir`) hoặc để trống để dùng mặc định trong `%LocalAppData%\AudioNovelify`.
2. Cho các file nhạc nền (`.mp3`, `.wav`...) vào thư mục đó; chúng thành các mood có thể chọn khi hòa âm.
3. Automatic ducking được áp dụng để giọng kể luôn nghe rõ trên nền nhạc.

---

## 6. Exports / Xuất file

The export set covers:

| Export | What you get |
|---|---|
| **M4B** | Audiobook with chapters and metadata |
| **MP4** | Video with scene images and mixed audio |
| **SRT** | Subtitles aligned to rendered chunks |
| **Podcast pack** | RSS feed + podcast profile + publish pack (Distribution module) |

**EN** — Renders and ffmpeg-dependent exports (MP4, and muxing for M4B) require **ffmpeg**. Setup lets you set an explicit `FfmpegPath`; otherwise the app auto-detects ffmpeg on PATH. Exports land in the project's `exports\` folder.
**VI** — Các xuất phụ thuộc ffmpeg (MP4, và ghép gói M4B) cần **ffmpeg** đã cài. Setup cho phép chỉ định đường dẫn `FfmpegPath`; nếu trống, ứng dụng tự tìm ffmpeg trong PATH. File xuất nằm trong thư mục `exports\` của dự án.

---

## 7. Troubleshooting / Khắc phục sự cố

### ffmpeg missing / thiếu ffmpeg
- **EN**: Install ffmpeg (`winget install Gyan.FFmpeg` or download from ffmpeg.org) and make sure `ffmpeg.exe` is on PATH, or set `FfmpegPath` in Setup. The sidecar `/health` report also tells you whether ffmpeg was found.
- **VI**: Cài ffmpeg (`winget install Gyan.FFmpeg` hoặc tải từ ffmpeg.org), đảm bảo `ffmpeg.exe` có trong PATH, hoặc đặt `FfmpegPath` trong Setup. Báo cáo `/health` của sidecar cũng cho biết ffmpeg đã được tìm thấy chưa.

### edge-tts / local sidecar TTS / giọng TTS cục bộ
- **EN**: The optional local sidecar (`engine\router.py`) uses edge-tts by default. Start it with `scripts\start-sidecar.ps1` — it checks/installs `fastapi`, `uvicorn`, `edge-tts` via `pip install --user` and health-checks `/health`. If the backend cannot synthesize, it returns 503 with an `install_hint` rather than a sine-wave fallback.
- **VI**: Sidecar cục bộ tùy chọn (`engine\router.py`) mặc định dùng edge-tts. Khởi động bằng `scripts\start-sidecar.ps1` — script tự kiểm tra/cài `fastapi`, `uvicorn`, `edge-tts` bằng `pip install --user` và kiểm tra `/health`. Nếu backend không tổng hợp được, nó trả 503 kèm `install_hint` thay vì im lặng phát sóng sine.

### Sidecar port / cổng sidecar
- **EN**: The sidecar listens on `127.0.0.1:4200` by default. If the port is occupied, `start-sidecar.ps1` warns you. The app's `SidecarUrl` in config must match (`http://127.0.0.1:4200`). Check with: `Invoke-RestMethod http://127.0.0.1:4200/health`.
- **VI**: Sidecar mặc định nghe tại `127.0.0.1:4200`. Nếu cổng bị chiếm, `start-sidecar.ps1` sẽ cảnh báo. `SidecarUrl` trong cấu hình ứng dụng phải khớp (`http://127.0.0.1:4200`). Kiểm tra: `Invoke-RestMethod http://127.0.0.1:4200/health`.

### TTS test fails / Kiểm tra TTS thất bại
- **EN**: Confirm the key belongs to the selected provider (an ElevenLabs key will not work against an OpenAI-compatible Base URL). Verify the model name and that the provider key has quota. Re-run **Test TTS Connection** in Setup after any change.
- **VI**: Xác nhận khóa thuộc đúng nhà cung cấp đã chọn (khóa ElevenLabs không dùng được với Base URL OpenAI-compatible). Kiểm tra tên model và hạn mức khóa. Nhấn lại **Test TTS Connection** trong Setup sau mọi thay đổi.

### App will not start / Ứng dụng không khởi động được
- **EN**: Install the .NET 10 Desktop Runtime, keep the publish folder intact, and check `%LocalAppData%\AudioNovelify\startup.log` and `config.json.bak` (a corrupt config is backed up automatically instead of being destroyed).
- **VI**: Cài .NET 10 Desktop Runtime, giữ nguyên thư mục publish, và kiểm tra `%LocalAppData%\AudioNovelify\startup.log` cùng `config.json.bak` (cấu hình hỏng được sao lưu tự động chứ không bị xóa).
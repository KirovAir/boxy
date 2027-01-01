<p align="center">
  <img src="docs/logo.png" alt="Boxy" width="140"/>
</p>

<p align="center">
  <a href="https://github.com/KirovAir/boxy/actions/workflows/build-and-deploy.yml"><img src="https://github.com/KirovAir/boxy/actions/workflows/build-and-deploy.yml/badge.svg" alt="Build and Deploy"/></a>
  <a href="https://github.com/KirovAir/boxy/pkgs/container/boxy"><img src="https://img.shields.io/badge/ghcr.io-kirovair%2Fboxy-blue?logo=docker" alt="Docker Image"/></a>
  <img src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white" alt=".NET 10"/>
  <img src="https://img.shields.io/badge/License-GPLv3-blue.svg" alt="License: GPL v3"/>
</p>

# Boxy

Boxy shares video and files from your own server. Upload something, get a link, and whoever opens it can watch it in the browser or download the original. It also works the other way: send someone a box link and their files land with you. They don't need an account.

Ever asked friends for the good photos from a trip and got sad, compressed thumbnails out of the group chat instead? Hand them a Boxy link and you get the originals.

It's a free, self-hosted alternative to Vimeo and WeTransfer, with a cat. 🐱

## Screenshots

<p align="center">
  <a href="docs/screenshots/dashboard.png"><img src="docs/screenshots/dashboard.png" alt="Dashboard" height="200"/></a>
  <a href="docs/screenshots/share-view.png"><img src="docs/screenshots/share-view.png" alt="Watching a shared file" height="200"/></a>
  <a href="docs/screenshots/upload-page.png"><img src="docs/screenshots/upload-page.png" alt="Drop-off page" height="200"/></a>
  <a href="docs/screenshots/stats.png"><img src="docs/screenshots/stats.png" alt="Statistics" height="200"/></a>
</p>
<p align="center"><sub>Your shares, a shared video, a box and the statistics. Click any to enlarge.</sub></p>

## Quick Start

```yaml
services:
  boxy:
    image: ghcr.io/kirovair/boxy:latest
    container_name: boxy
    restart: unless-stopped
    ports:
      - "3895:3895"
    environment:
      Admin__Email: "admin@example.com"
      Admin__Password: "change-me"
      PUID: "1000"
      PGID: "1000"
    volumes:
      - ./data:/data
```

Save this as `docker-compose.yml`, set a strong `Admin__Password`, run `docker compose up -d` and sign in at `http://localhost:3895`.

## What's in the box

- **Video that plays.** Formats a browser can't handle are converted once. Devices that play H.265 get the H.265 version, Safari and iPhones get HLS, everything else gets H.264.
- **Originals stay as they are.** Conversion makes an extra copy. A download is always the file you uploaded.
- **Big files.** Uploads go in chunks and pick up where they left off when the connection drops.
- **Boxes to receive files.** You see who sent what, and you can let everyone in a box see each other's files.
- **Control per share.** A password, a download limit, your own link, and a log of who viewed it and from where.
- **Accounts.** Let others in with their own shares and boxes, a storage limit and automatic deletion.
- **Notifications.** An email or a webhook when something lands in a box.
- **English and Dutch.** Visitor pages follow the browser's language. The admin is in English.
- **An API.** Upload from a script or an agent with a key from your account page. Your own instance explains how at `/api`.

Boxy is one process and one SQLite file, with FFmpeg in the image. Files go on local disk, S3 or Azure, and identical files are stored once. The front end is Bootstrap plus about 95 KB of plain JavaScript, and the browser's own player plays the video. A small VPS is enough, though converting long videos takes a while there.

## Installation

Boxy ships as a single container with FFmpeg bundled. It needs one volume at `/data` and an admin password. Images are published to [GitHub Container Registry](https://github.com/KirovAir/boxy/pkgs/container/boxy) for amd64 and arm64.

### Docker Run

```bash
docker run -d \
  --name boxy \
  -p 3895:3895 \
  -e Admin__Password="change-me" \
  -e PUID=1000 -e PGID=1000 \
  -v "$(pwd)/data:/data" \
  --restart unless-stopped \
  ghcr.io/kirovair/boxy:latest
```

### Build from source

One multi-stage build restores, publishes, and packages the image from a clean checkout:

```bash
docker build -t boxy:latest -f Boxy.Web/Dockerfile .
```

For local development (needs the .NET 10 SDK and FFmpeg on your PATH):

```bash
Admin__Password=dev StoragePath=./data/storage \
ConnectionStrings__DefaultConnection="Data Source=./data/boxy.db" \
dotnet run --project Boxy.Web
```

### Running the tests

```bash
dotnet test
```

## Configuration

Settings come from environment variables (or `appsettings.json`). Defaults are sensible, so you mainly need an admin password. Nested keys use a double underscore, like `Admin__Password`.

| Variable | Description | Default |
|---|---|---|
| `Admin__Password` | Password for the first-run admin account, created on first launch. Login is disabled while empty. | *(empty)* |
| `Admin__Email` | Email the first-run admin signs in with (accounts log in by username or email). | `admin` |
| `Admin__Username` | Optional handle the first-run admin can sign in with, alongside the email. | *(empty)* |
| `PublicBaseUrl` | The address people visit, like `https://share.example.com`. Needed behind a proxy, otherwise links start with `http`. | *(empty)* |
| `ConnectionStrings__DefaultConnection` | SQLite connection string. | `Data Source=/data/boxy.db` |
| `StoragePath` | Where uploaded files are stored (and always the local scratch area, whatever the backend). | `/data/storage` |
| `Storage__Provider` | Where finished content lives: `filesystem`, `s3`, or `azure`. | `filesystem` |
| `Storage__MinFreeDiskMb` | Uploads stop when less than this is free on the disk. `0` turns it off. | `2048` |
| `Email__Provider` | Drop-off email notifications: `none` or `smtp`. | `none` |
| `PUID` / `PGID` | Host user/group to run as, for volume ownership. | `888` |

On first launch Boxy creates the admin account from `Admin__Password` and adopts any existing content under it; after that, accounts are managed in the app under Settings. If an upgrade ever leaves the instance without an admin, restart with `Admin__Password` set and the configured account is restored to admin. Registration is off by default, so it stays a single-admin instance until you turn it on. Accounts sign in with a username or an email.

The `/data` volume holds the SQLite database and uploaded files, so back it up.

### Reverse proxy

Put your proxy in front of port `3895` and set `PublicBaseUrl` to the https address. For nginx, Nginx Proxy Manager or NPMplus, these lines matter for uploads:

```nginx
client_max_body_size 0;
proxy_request_buffering off;
proxy_http_version 1.1;
client_body_buffer_size 16m;
```

**Settings → Server** has the full example, the WAF paths to exclude and a test that checks whether uploads get through.

### Storage backends

By default content is stored on the local disk under `StoragePath`. To keep it in object storage instead, set `Storage__Provider` and the matching keys. Uploads, chunk staging, and ffmpeg still use local scratch (under `StoragePath`); only finished content is sent to the backend, and byte-range playback is streamed back through the app.

- **S3, or anything compatible like MinIO, R2 or Backblaze:** `Storage__Provider=s3`, `Storage__S3__Bucket`, `Storage__S3__AccessKey`, `Storage__S3__SecretKey`, `Storage__S3__Region`. For a non-AWS endpoint also set `Storage__S3__ServiceUrl` (and keep `Storage__S3__ForcePathStyle=true`).
- **Azure Blob Storage:** `Storage__Provider=azure`, `Storage__Azure__ConnectionString`, `Storage__Azure__Container`.

The bucket or container is created on startup if it doesn't exist. Switching later doesn't move existing files. `docker-compose.dev.yml` brings up MinIO, Azurite, and MailCatcher for trying these locally.

### Email notifications

Box owners can opt in (per box) to an email when files are dropped in, and owners are emailed before expired content is deleted. Configure SMTP either in the app under **Settings → Email** (host, port, security, from, username, password, with a "send test email" button) or via environment: `Email__Provider=smtp` with `Email__Smtp__Host`, `Email__Smtp__Port`, `Email__Smtp__Security` (`none` / `starttls` / `ssl` / `auto`), optional `Email__Smtp__User` and `Email__Smtp__Password`, and `Email__From`. In-app settings take precedence; until you save any, the environment values are used. The SMTP password saved in-app is encrypted at rest (Data Protection keys live in the database, not on disk). A webhook per box is also available and needs no configuration.

### Video quality

Under **Settings → Video** you choose what happens to new videos, and the quality, resolution, speed and bitrate for the ones that get converted. Originals never change, and videos that were already converted keep their version until you pick Convert again.

An Intel GPU makes converting a lot faster. Pass `/dev/dri` to the container (there's an example in [docker-compose.yml](docker-compose.yml)) and choose Hardware as the encoder.

The FFmpeg binary paths (`Ffmpeg__FfmpegPath`, `Ffmpeg__FfprobePath`) can only be set through the environment.

## Built With

- [.NET 10](https://dotnet.microsoft.com/) and ASP.NET Core MVC
- [FFmpeg](https://ffmpeg.org/) for probing, posters, and transcoding
- [SQLite](https://www.sqlite.org/) via [EF Core](https://learn.microsoft.com/ef/core/)
- [Bootstrap](https://getbootstrap.com/) for the interface

## License

Boxy is free software, Copyright © 2026 KirovAir, licensed under the [GNU General Public License v3.0](LICENSE.md).

Third-party components are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

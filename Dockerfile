# Patched jellyfin-ffmpeg8 (github.com/sjwheel/jellyfin-ffmpeg, adds dovi_rpu convert=p81).
# Tag = fork commit; built by Tekton, recorded in sjwheel/ansi pins/jellyfin-ffmpeg-deb.txt.
ARG FFMPEG_DEB=harbor.sjwheel.net/jellyfin/jellyfin-ffmpeg-deb:b5f5e79cb08d769137f516aae2a5ff33b42fc1e2

FROM ${FFMPEG_DEB} AS ffmpeg-deb

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS builder
WORKDIR /src
COPY . .
RUN dotnet publish Jellyfin.Server --configuration Release -r linux-x64 --self-contained true --output /out

FROM jellyfin/jellyfin:12.4
# The upstream base image freezes its Debian packages at release time; pull
# trixie security fixes on every build (HarborDeployedImageCriticalCVE,
# sjwheel/alerts#34). Done before installing our ffmpeg deb so the repo's
# jellyfin-ffmpeg8 can never replace the patched one.
RUN apt-get update \
 && DEBIAN_FRONTEND=noninteractive apt-get -y upgrade \
 && rm -rf /var/lib/apt/lists/*
COPY --from=ffmpeg-deb /jellyfin-ffmpeg8_*.deb /tmp/
RUN dpkg -i /tmp/jellyfin-ffmpeg8_*.deb \
 && rm -f /tmp/jellyfin-ffmpeg8_*.deb \
 && /usr/lib/jellyfin-ffmpeg/ffmpeg -hide_banner -h bsf=dovi_rpu | grep -q p81
COPY --from=builder /out/ /jellyfin/

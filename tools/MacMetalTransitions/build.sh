#!/bin/bash
# Build a private FFmpeg; never replace the system or Homebrew binary.
set -euo pipefail
[[ $(uname -s) == Darwin && $(uname -m) == arm64 ]] || { echo "Requires Apple Silicon macOS" >&2; exit 1; }
[[ $(sw_vers -productVersion | cut -d. -f1) -ge 26 ]] || { echo "Requires macOS 26+" >&2; exit 1; }
here=$(cd "$(dirname "$0")" && pwd)
dest="${HOME}/.tiktok_publisher/tools/metal4-v1"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
cd "$tmp"
if [[ -n "${FFMPEG_TARBALL:-}" ]]; then
    cp "$FFMPEG_TARBALL" source.tar.xz
else
    curl -fLsS --retry 2 https://ffmpeg.org/releases/ffmpeg-8.1.2.tar.xz -o source.tar.xz
fi
echo '464beb5e7bf0c311e68b45ae2f04e9cc2af88851abb4082231742a74d97b524c  source.tar.xz' | shasum -a 256 -c -
tar -xf source.tar.xz
cd ffmpeg-8.1.2
cp "$here"/{vf_tttransition.c,renderer.h,renderer.m} libavfilter/
xxd -i <"$here/transition.metal" >libavfilter/tt_shader.inc
sed -i '' '/extern const FFFilter ff_vf_xfade;/a\
extern const FFFilter ff_vf_tttransition;
' libavfilter/allfilters.c
printf '\nOBJS-$(CONFIG_TTTRANSITION_FILTER) += vf_tttransition.o renderer.o\nlibavfilter/renderer.o: OBJCFLAGS += -fobjc-arc\n' >>libavfilter/Makefile
./configure --disable-everything --disable-autodetect --disable-doc --disable-network --disable-debug \
    --disable-ffplay --disable-ffprobe --enable-ffmpeg --enable-videotoolbox --enable-gpl --enable-libx264 \
    --enable-protocol=file --enable-demuxer=mov --enable-muxer=mp4 --enable-decoder=hevc,h264,aac \
    --enable-hwaccel=hevc_videotoolbox,h264_videotoolbox --enable-encoder=h264_videotoolbox,libx264,aac \
    --enable-parser=hevc,h264,aac --enable-filter=tttransition,scale,format,setsar,setparams,setpts,fps,trim,select,atempo,aresample,aformat,atrim,asetpts,hwdownload,buffer,buffersink,abuffer,abuffersink,acrossfade,settb,equalizer \
    --extra-cflags=-mmacosx-version-min=26.0 --extra-ldflags='-mmacosx-version-min=26.0 -framework Foundation -framework Metal -framework CoreVideo'
make -j"$(sysctl -n hw.logicalcpu)" ffmpeg
./ffmpeg -hide_banner -filters | grep ' tttransition '
mkdir -p "$dest"
stage=$(mktemp "$dest/.ffmpeg.XXXXXX")
trap 'rm -rf "$tmp"; rm -f "$stage"' EXIT
install -m 755 ffmpeg "$stage"
mv -f "$stage" "$dest/ffmpeg"
echo "Installed: $dest/ffmpeg"

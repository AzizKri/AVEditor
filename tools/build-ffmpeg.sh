#!/bin/bash
# Builds the trimmed, fully static ffmpeg.exe + ffprobe.exe that ship in VideoEditor/ffmpeg/.
#
# Needs MSYS2 (https://www.msys2.org) with, in the UCRT64 environment:
#   pacman -S --needed make diffutils nasm pkgconf mingw-w64-ucrt-x86_64-gcc mingw-w64-ucrt-x86_64-pkgconf \
#     mingw-w64-ucrt-x86_64-nasm mingw-w64-ucrt-x86_64-x264 mingw-w64-ucrt-x86_64-x265 mingw-w64-ucrt-x86_64-dav1d \
#     mingw-w64-ucrt-x86_64-ffnvcodec-headers mingw-w64-ucrt-x86_64-amf-headers mingw-w64-ucrt-x86_64-libvpl
#
# Usage (UCRT64 shell): bash build-ffmpeg.sh <work folder>
# Output: <work folder>/out/ffmpeg.exe and ffprobe.exe. Check them with "objdump -p" (only Windows DLLs),
# then copy them into VideoEditor/ffmpeg/.
#
# Anything not enabled below is left out, so Extra args / edited commands can only use what's listed.
set -e
FFVER=8.1.4
mkdir -p "${1:?work folder}" && cd "$1"
if [ ! -d "src/ffmpeg-$FFVER" ]; then
  curl -sSLfO "https://ffmpeg.org/releases/ffmpeg-$FFVER.tar.xz"
  mkdir -p src && tar -xJf "ffmpeg-$FFVER.tar.xz" -C src
fi
SRC="$PWD/src/ffmpeg-$FFVER"
JOBS=$(nproc)
# x265.pc asks for the shared libgcc_s; use a copy without it so ffmpeg.exe stays self-contained.
mkdir -p pc && sed 's/-lgcc_s//g' "$(pkg-config --variable=pcfiledir x265)/x265.pc" > pc/x265.pc
export PKG_CONFIG_PATH="$PWD/pc:$PKG_CONFIG_PATH"

DEMUX="mov,matroska,avi,flv,mpegts,mpegps,mp3,wav,aac,ogg,concat"
VDEC="h264,hevc,av1,libdav1d,vp8,vp9,mpeg4,mpeg2video,mjpeg,png,rawvideo,wrapped_avframe"
ADEC="aac,aac_latm,opus,mp3,mp3float,mp2,ac3,eac3,flac,vorbis,alac,pcm_s16le,pcm_s24le,pcm_s32le,pcm_f32le"
PARSE="h264,hevc,av1,vp8,vp9,mpeg4video,mpegvideo,mjpeg,png,aac,aac_latm,opus,mpegaudio,ac3,flac,vorbis"
COMMON=(
  --disable-everything --disable-doc --disable-debug --disable-network --disable-autodetect
  --disable-ffplay --enable-gpl --enable-version3
  --enable-static --disable-shared --pkg-config-flags=--static --extra-ldflags=-static --extra-libs=-lstdc++ --extra-ldexeflags="-static-libgcc -static-libstdc++"
  --enable-libdav1d
  --enable-zlib
  --enable-protocol=file,pipe
  --enable-demuxer=$DEMUX --enable-decoder=$VDEC,$ADEC --enable-parser=$PARSE --enable-bsfs
)

# --- ffmpeg: decode + encode + filters
mkdir -p out build-ffmpeg && cd build-ffmpeg
[ -f config.h ] || "$SRC/configure" "${COMMON[@]}" --disable-ffprobe \
  --enable-libx264 --enable-libx265 \
  --enable-ffnvcodec --enable-nvenc --enable-nvdec --enable-amf --enable-libvpl \
  --enable-d3d11va --enable-dxva2 \
  --enable-hwaccel=h264_d3d11va,h264_d3d11va2,h264_dxva2,h264_nvdec,hevc_d3d11va,hevc_d3d11va2,hevc_dxva2,hevc_nvdec,av1_d3d11va,av1_d3d11va2,av1_dxva2,av1_nvdec,vp9_d3d11va,vp9_d3d11va2,vp9_dxva2,vp9_nvdec \
  --enable-encoder=libx264,libx265,h264_nvenc,hevc_nvenc,av1_nvenc,h264_amf,hevc_amf,av1_amf,h264_qsv,hevc_qsv,av1_qsv,aac,mjpeg,png,rawvideo,pcm_s16le,wrapped_avframe \
  --enable-muxer=mp4,mov,matroska,webm,null,rawvideo,pcm_s16le,image2,image2pipe,mjpeg,wav,adts \
  --enable-avdevice --enable-indev=lavfi \
  --enable-filter=scale,fps,format,null,anull,copy,volume,amix,amerge,pan,aresample,aformat,loudnorm,dynaudnorm,ebur128,volumedetect,setpts,asetpts,setsar,setdar,trim,atrim,crop,pad,hflip,vflip,transpose,concat,split,asplit,afade,fade,xfade,acrossfade,color,nullsrc,anullsrc,testsrc2,sine,anoisesrc,hwdownload,hwupload \
  --prefix="$PWD/../out" > configure.log
make -j"$JOBS" ffmpeg.exe > make.log 2>&1
strip -o ../out/ffmpeg.exe ffmpeg.exe
cd ..

# --- ffprobe: reading only
mkdir -p build-ffprobe && cd build-ffprobe
[ -f config.h ] || "$SRC/configure" "${COMMON[@]}" --disable-ffmpeg --prefix="$PWD/../out" > configure.log
make -j"$JOBS" ffprobe.exe > make.log 2>&1
strip -o ../out/ffprobe.exe ffprobe.exe
cd ..

ls -la out

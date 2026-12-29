#pragma once
// Portable Rigmesh ProximityVoiceRouter wire protocol (RMAD v1 + TCP framing)
// for civ13-voice.exe (issue #5122 Phase 4/5). Zero Windows or SDK headers so
// tests/rigmesh_voice_tests.cpp verifies every rule offline.
#include <algorithm>
#include <array>
#include <cstdint>
#include <cstring>
#include <deque>
#include <map>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

namespace civ13::voice::rigmesh {

constexpr std::array<uint8_t, 4> kRmadMagic = {'R', 'M', 'A', 'D'};
constexpr uint8_t kRmadVersion = 1;
constexpr std::size_t kRmadHeaderSize = 32;
constexpr uint16_t kRmadMaxPayload = 65535;
// Canonical rigmesh-audio AudioSampleFormat packet codes:
// 0 = s16le, 1 = f32le, 2 = ima_adpcm, 3 = opus.
constexpr uint8_t kCodecS16le = 0;
constexpr uint8_t kCodecImaAdpcm = 2;
constexpr uint32_t kDefaultSampleRate = 48000;
constexpr std::size_t kFrameSamples10ms = 480;
constexpr std::size_t kMaxWireFrame = 65600;
constexpr std::size_t kImaAdpcmHeaderSize = 4;

struct RmadHeader {
  uint8_t codec = kCodecS16le;
  uint8_t channels = 1;
  uint8_t flags = 0;
  uint32_t stream_id = 0;
  uint32_t seq = 0;
  uint32_t sample_rate = kDefaultSampleRate;
  uint16_t frame_count = 0;
  uint64_t pts_us = 0;
  uint16_t payload_len = 0;
};

inline void write_be16(uint8_t *dst, uint16_t v) {
  dst[0] = static_cast<uint8_t>((v >> 8) & 0xFFu);
  dst[1] = static_cast<uint8_t>(v & 0xFFu);
}

inline uint16_t read_be16(const uint8_t *src) {
  return static_cast<uint16_t>((static_cast<uint16_t>(src[0]) << 8) | src[1]);
}

inline void write_be32(uint8_t *dst, uint32_t v) {
  dst[0] = static_cast<uint8_t>((v >> 24) & 0xFFu);
  dst[1] = static_cast<uint8_t>((v >> 16) & 0xFFu);
  dst[2] = static_cast<uint8_t>((v >> 8) & 0xFFu);
  dst[3] = static_cast<uint8_t>(v & 0xFFu);
}

inline uint32_t read_be32(const uint8_t *src) {
  return (static_cast<uint32_t>(src[0]) << 24) |
         (static_cast<uint32_t>(src[1]) << 16) |
         (static_cast<uint32_t>(src[2]) << 8) |
         static_cast<uint32_t>(src[3]);
}

inline void write_be64(uint8_t *dst, uint64_t v) {
  write_be32(dst, static_cast<uint32_t>((v >> 32) & 0xFFFFFFFFu));
  write_be32(dst + 4, static_cast<uint32_t>(v & 0xFFFFFFFFu));
}

inline uint64_t read_be64(const uint8_t *src) {
  return (static_cast<uint64_t>(read_be32(src)) << 32) |
         static_cast<uint64_t>(read_be32(src + 4));
}

inline std::optional<std::string> encode_rmad(const RmadHeader &h, std::string_view payload) {
  if (h.channels < 1 || h.channels > 16 || h.sample_rate < 8000 || h.sample_rate > 384000)
    return std::nullopt;
  if (payload.size() > kRmadMaxPayload) return std::nullopt;
  std::string out(kRmadHeaderSize + payload.size(), '\0');
  auto *b = reinterpret_cast<uint8_t *>(out.data());
  b[0] = kRmadMagic[0];
  b[1] = kRmadMagic[1];
  b[2] = kRmadMagic[2];
  b[3] = kRmadMagic[3];
  b[4] = kRmadVersion;
  b[5] = h.codec;
  b[6] = h.channels;
  b[7] = h.flags;
  write_be32(b + 8, h.stream_id);
  write_be32(b + 12, h.seq);
  write_be32(b + 16, h.sample_rate);
  write_be16(b + 20, h.frame_count);
  write_be64(b + 22, h.pts_us);
  write_be16(b + 30, static_cast<uint16_t>(payload.size()));
  if (!payload.empty()) std::memcpy(out.data() + kRmadHeaderSize, payload.data(), payload.size());
  return out;
}

inline std::optional<std::pair<RmadHeader, std::string_view>> decode_rmad(std::string_view bytes) {
  if (bytes.size() < kRmadHeaderSize) return std::nullopt;
  const auto *b = reinterpret_cast<const uint8_t *>(bytes.data());
  if (b[0] != kRmadMagic[0] || b[1] != kRmadMagic[1] || b[2] != kRmadMagic[2] || b[3] != kRmadMagic[3])
    return std::nullopt;
  if (b[4] != kRmadVersion) return std::nullopt;
  RmadHeader h;
  h.codec = b[5];
  h.channels = b[6];
  h.flags = b[7];
  h.stream_id = read_be32(b + 8);
  h.seq = read_be32(b + 12);
  h.sample_rate = read_be32(b + 16);
  h.frame_count = read_be16(b + 20);
  h.pts_us = read_be64(b + 22);
  h.payload_len = read_be16(b + 30);
  if (h.channels < 1 || h.channels > 16) return std::nullopt;
  if (bytes.size() != kRmadHeaderSize + h.payload_len) return std::nullopt;
  return std::make_pair(h, bytes.substr(kRmadHeaderSize, h.payload_len));
}

inline std::optional<std::string> make_hello(std::string_view world, std::string_view user_id,
                                             std::string_view channel, std::string_view token) {
  if (world.empty() || user_id.empty() || channel.empty() || token.size() < 16)
    return std::nullopt;
  auto has_bad = [](std::string_view s) {
    for (char c : s) {
      if (c == ' ' || c == '\r' || c == '\n' || c == '\t' || static_cast<unsigned char>(c) < 0x20)
        return true;
    }
    return false;
  };
  if (has_bad(world) || has_bad(user_id) || has_bad(channel) || has_bad(token))
    return std::nullopt;
  std::string line = "HELLO ";
  line.append(world).push_back(' ');
  line.append(user_id).push_back(' ');
  line.append(channel).push_back(' ');
  line.append(token).push_back('\n');
  if (line.size() > 512) return std::nullopt;
  return line;
}

inline std::optional<std::string> make_wire_frame(char channel_byte, std::string_view rmad_bytes) {
  if (channel_byte != 'p' && channel_byte != 'r' && channel_byte != 't') return std::nullopt;
  if (rmad_bytes.size() < kRmadHeaderSize || 1 + rmad_bytes.size() > kMaxWireFrame)
    return std::nullopt;
  std::string out(5 + rmad_bytes.size(), '\0');
  write_be32(reinterpret_cast<uint8_t *>(out.data()), static_cast<uint32_t>(1 + rmad_bytes.size()));
  out[4] = channel_byte;
  std::memcpy(out.data() + 5, rmad_bytes.data(), rmad_bytes.size());
  return out;
}

struct WireFrame {
  char channel = 'p';
  std::string rmad;
};

// Pulls one complete wire frame from `buffer` when available. Sets `error` on malformed length.
inline std::optional<WireFrame> take_wire_frame(std::string &buffer, bool &error) {
  error = false;
  if (buffer.size() < 4) return std::nullopt;
  const uint32_t len = read_be32(reinterpret_cast<const uint8_t *>(buffer.data()));
  if (len < 1 + kRmadHeaderSize || len > kMaxWireFrame) {
    error = true;
    return std::nullopt;
  }
  if (buffer.size() < 4 + len) return std::nullopt;
  WireFrame out;
  out.channel = buffer[4];
  out.rmad.assign(buffer.data() + 5, len - 1);
  buffer.erase(0, 4 + len);
  if (out.channel != 'p' && out.channel != 'r' && out.channel != 't') {
    error = true;
    return std::nullopt;
  }
  return out;
}

struct Endpoint {
  std::string host;
  uint16_t port = 0;
};

inline std::optional<Endpoint> parse_endpoint(std::string_view url) {
  if (url.substr(0, 6) == "tcp://") url.remove_prefix(6);
  const std::size_t colon = url.rfind(':');
  if (colon == std::string_view::npos || colon == 0 || colon + 1 >= url.size())
    return std::nullopt;
  std::string_view host = url.substr(0, colon);
  std::string_view port_str = url.substr(colon + 1);
  if (port_str.size() > 5) return std::nullopt;
  unsigned port = 0;
  for (char c : port_str) {
    if (c < '0' || c > '9') return std::nullopt;
    port = port * 10 + static_cast<unsigned>(c - '0');
  }
  if (port == 0 || port > 65535) return std::nullopt;
  for (char c : host) {
    const bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                    (c >= '0' && c <= '9') || c == '.' || c == '-' || c == '_';
    if (!ok) return std::nullopt;
  }
  return Endpoint{std::string(host), static_cast<uint16_t>(port)};
}

// Scales interleaved S16LE samples in place by percent (0..200) with saturation.
inline void scale_pcm_s16le(std::vector<int16_t> &samples, int volume_percent) {
  const int clamped = std::clamp(volume_percent, 0, 200);
  if (clamped == 100) return;
  if (clamped == 0) {
    std::fill(samples.begin(), samples.end(), static_cast<int16_t>(0));
    return;
  }
  for (int16_t &s : samples) {
    const int scaled = (static_cast<int>(s) * clamped) / 100;
    s = static_cast<int16_t>(std::clamp(scaled, -32768, 32767));
  }
}

// Standard DVI/IMA 4-bit ADPCM tables (192 kbps payload at 48 kHz mono vs 768 kbps S16LE).
constexpr std::array<int, 16> kImaIndexTable = {
    -1, -1, -1, -1, 2, 4, 6, 8,
    -1, -1, -1, -1, 2, 4, 6, 8,
};

constexpr std::array<int, 89> kImaStepTable = {
    7,     8,     9,     10,    11,    12,    13,    14,    16,    17,
    19,    21,    23,    25,    28,    31,    34,    37,    41,    45,
    50,    55,    60,    66,    73,    80,    88,    97,    107,   118,
    130,   143,   157,   173,   190,   209,   230,   253,   279,   307,
    337,   371,   408,   449,   494,   544,   598,   658,   724,   796,
    876,   963,   1060,  1166,  1282,  1411,  1552,  1707,  1878,  2066,
    2272,  2499,  2749,  3024,  3327,  3660,  4026,  4428,  4871,  5358,
    5894,  6484,  7132,  7845,  8630,  9493,  10442, 11487, 12635, 13899,
    15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767,
};

struct ImaAdpcmState {
  int32_t predictor = 0;
  int8_t step_index = 0;
  void reset() {
    predictor = 0;
    step_index = 0;
  }
};

inline uint8_t encode_ima_adpcm_nibble(int16_t sample, ImaAdpcmState &state) {
  int step = kImaStepTable[static_cast<std::size_t>(std::clamp<int>(state.step_index, 0, 88))];
  int32_t diff = static_cast<int32_t>(sample) - state.predictor;
  uint8_t nibble = 0;
  if (diff < 0) {
    nibble = 8;
    diff = -diff;
  }
  int32_t delta = step >> 3;
  if (diff >= step) {
    nibble |= 4;
    diff -= step;
    delta += step;
  }
  step >>= 1;
  if (diff >= step) {
    nibble |= 2;
    diff -= step;
    delta += step;
  }
  step >>= 1;
  if (diff >= step) {
    nibble |= 1;
    delta += step;
  }
  if (nibble & 8) state.predictor -= delta;
  else state.predictor += delta;
  state.predictor = std::clamp<int32_t>(state.predictor, -32768, 32767);
  state.step_index = static_cast<int8_t>(
      std::clamp<int>(state.step_index + kImaIndexTable[nibble & 0x0Fu], 0, 88));
  return nibble;
}

inline int16_t decode_ima_adpcm_nibble(uint8_t nibble, ImaAdpcmState &state) {
  const int step = kImaStepTable[static_cast<std::size_t>(std::clamp<int>(state.step_index, 0, 88))];
  int32_t delta = step >> 3;
  if (nibble & 4) delta += step;
  if (nibble & 2) delta += step >> 1;
  if (nibble & 1) delta += step >> 2;
  if (nibble & 8) state.predictor -= delta;
  else state.predictor += delta;
  state.predictor = std::clamp<int32_t>(state.predictor, -32768, 32767);
  state.step_index = static_cast<int8_t>(
      std::clamp<int>(state.step_index + kImaIndexTable[nibble & 0x0Fu], 0, 88));
  return static_cast<int16_t>(state.predictor);
}

// Encodes mono S16LE samples into a self-contained IMA-ADPCM frame:
// [predictor_le16 (2B)][step_index (1B)][reserved 0 (1B)][packed low-nibble-first 4-bit codes].
inline std::string encode_ima_adpcm(const int16_t *samples, std::size_t count,
                                    ImaAdpcmState &state) {
  if (!samples || count == 0) return {};
  const std::size_t data_bytes = (count + 1) / 2;
  std::string out(kImaAdpcmHeaderSize + data_bytes, '\0');
  auto *b = reinterpret_cast<uint8_t *>(out.data());
  const int16_t pred = static_cast<int16_t>(std::clamp<int32_t>(state.predictor, -32768, 32767));
  b[0] = static_cast<uint8_t>(static_cast<uint16_t>(pred) & 0xFFu);
  b[1] = static_cast<uint8_t>((static_cast<uint16_t>(pred) >> 8) & 0xFFu);
  b[2] = static_cast<uint8_t>(std::clamp<int>(state.step_index, 0, 88));
  b[3] = 0;
  for (std::size_t i = 0; i < count; ++i) {
    const uint8_t nib = encode_ima_adpcm_nibble(samples[i], state);
    if ((i & 1u) == 0u) b[kImaAdpcmHeaderSize + (i >> 1)] = nib;
    else b[kImaAdpcmHeaderSize + (i >> 1)] |= static_cast<uint8_t>(nib << 4);
  }
  return out;
}

// Decodes a self-contained IMA-ADPCM frame payload back into mono S16LE samples.
// Returns std::nullopt on truncated payload or out-of-range step index.
inline std::optional<std::vector<int16_t>> decode_ima_adpcm(std::string_view payload,
                                                            std::size_t expected_frames = 0,
                                                            ImaAdpcmState *out_state = nullptr) {
  if (payload.size() < kImaAdpcmHeaderSize) return std::nullopt;
  const auto *b = reinterpret_cast<const uint8_t *>(payload.data());
  const uint8_t step_idx = b[2];
  if (step_idx > 88) return std::nullopt;
  const std::size_t data_bytes = payload.size() - kImaAdpcmHeaderSize;
  const std::size_t available = data_bytes * 2;
  const std::size_t count = expected_frames > 0 ? (std::min)(expected_frames, available) : available;
  if (expected_frames > available) return std::nullopt;
  ImaAdpcmState state;
  state.predictor = static_cast<int16_t>(static_cast<uint16_t>(b[0]) |
                                         (static_cast<uint16_t>(b[1]) << 8));
  state.step_index = static_cast<int8_t>(step_idx);
  std::vector<int16_t> out(count, 0);
  for (std::size_t i = 0; i < count; ++i) {
    const uint8_t byte = b[kImaAdpcmHeaderSize + (i >> 1)];
    const uint8_t nib = (i & 1u) == 0u ? (byte & 0x0Fu) : ((byte >> 4) & 0x0Fu);
    out[i] = decode_ima_adpcm_nibble(nib, state);
  }
  if (out_state) *out_state = state;
  return out;
}

constexpr std::size_t kMaxQueuedSamplesPerSpeaker = kDefaultSampleRate / 10; // 100ms cap
constexpr std::size_t kMaxTrackedStreams = 64;

// Per-speaker additive S16LE mixer so simultaneous Rigmesh speakers are summed
// sample-for-sample instead of concatenated end-to-end into the render buffer.
class SpeakerMixer {
public:
  void push(uint32_t stream_id, const int16_t *samples, std::size_t count) {
    if (!samples || count == 0) return;
    auto it = streams_.find(stream_id);
    if (it == streams_.end()) {
      if (streams_.size() >= kMaxTrackedStreams) return;
      it = streams_.emplace(stream_id, std::deque<int16_t>{}).first;
    }
    auto &q = it->second;
    q.insert(q.end(), samples, samples + count);
    if (q.size() > kMaxQueuedSamplesPerSpeaker) {
      const std::size_t drop = q.size() - kMaxQueuedSamplesPerSpeaker;
      q.erase(q.begin(), q.begin() + static_cast<std::ptrdiff_t>(drop));
    }
  }

  std::vector<int16_t> mix_available(int volume_percent,
                                     std::size_t max_samples = kMaxQueuedSamplesPerSpeaker) {
    std::size_t out_len = 0;
    for (const auto &[id, q] : streams_) out_len = (std::max)(out_len, q.size());
    out_len = (std::min)(out_len, max_samples);
    if (out_len == 0) return {};

    const int clamped_vol = std::clamp(volume_percent, 0, 200);
    std::vector<int16_t> out(out_len, 0);
    for (std::size_t i = 0; i < out_len; ++i) {
      int32_t sum = 0;
      for (auto &[id, q] : streams_) {
        if (!q.empty()) {
          sum += static_cast<int32_t>(q.front());
          q.pop_front();
        }
      }
      if (clamped_vol == 0) {
        out[i] = 0;
      } else {
        const int64_t scaled = (static_cast<int64_t>(sum) * clamped_vol) / 100;
        out[i] = static_cast<int16_t>(std::clamp<int64_t>(scaled, -32768, 32767));
      }
    }
    for (auto it = streams_.begin(); it != streams_.end();) {
      if (it->second.empty()) it = streams_.erase(it);
      else ++it;
    }
    return out;
  }

  void clear() { streams_.clear(); }
  std::size_t active_streams() const { return streams_.size(); }

private:
  std::map<uint32_t, std::deque<int16_t>> streams_;
};

// Active outbound channel byte chosen from fresh game PTT flags, or 0 when silent.
inline char active_channel(bool fresh, bool muted, bool deafened, bool speak,
                           bool talk, bool radio_talk, bool team_talk) {
  if (!fresh || muted || deafened || !speak) return 0;
  if (radio_talk) return 'r';
  if (team_talk) return 't';
  if (talk) return 'p';
  return 0;
}

} // namespace civ13::voice::rigmesh

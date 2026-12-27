// Offline contract tests for Rigmesh RMAD v1 wire framing, audio scaling,
// endpoint parsing, and dual-transport game state / token parsing.
#include "../voice/rigmesh_voice.hpp"
#include "../voice/region_voice.hpp"
#include "../voice/voice_controls.hpp"

#include <cassert>
#include <cmath>
#include <cstdio>
#include <string>
#include <vector>

using namespace civ13::voice;

int main() {
  // RMAD v1 round-trip.
  std::string payload(320, '\x12');
  rigmesh::RmadHeader h;
  h.codec = rigmesh::kCodecS16le;
  h.channels = 1;
  h.stream_id = 42;
  h.seq = 7;
  h.sample_rate = 48000;
  h.frame_count = 160;
  h.pts_us = 123456789ULL;
  auto encoded = rigmesh::encode_rmad(h, payload);
  assert(encoded.has_value());
  assert(encoded->size() == 32 + payload.size());
  auto decoded = rigmesh::decode_rmad(*encoded);
  assert(decoded.has_value());
  assert(decoded->first.stream_id == 42);
  assert(decoded->first.seq == 7);
  assert(decoded->first.frame_count == 160);
  assert(decoded->first.pts_us == 123456789ULL);
  assert(decoded->second == payload);

  // Wire framing round-trip and bad length rejection.
  auto wire = rigmesh::make_wire_frame('r', *encoded);
  assert(wire.has_value());
  std::string buf = *wire;
  bool err = false;
  auto frame = rigmesh::take_wire_frame(buf, err);
  assert(!err && frame.has_value() && frame->channel == 'r' && frame->rmad == *encoded);
  assert(buf.empty());

  std::string bad("\x00\x00\x00\x05xxxxx", 9);
  auto bad_frame = rigmesh::take_wire_frame(bad, err);
  assert(err && !bad_frame.has_value());

  // Handshake formatting.
  auto hello = rigmesh::make_hello("tdm", "1001", "all", std::string(32, 'a'));
  assert(hello.has_value() && *hello == "HELLO tdm 1001 all " + std::string(32, 'a') + "\n");
  assert(!rigmesh::make_hello("tdm bad", "1001", "all", std::string(32, 'a')).has_value());
  assert(!rigmesh::make_hello("tdm", "1001", "all", "short").has_value());

  // Endpoint parsing.
  auto ep = rigmesh::parse_endpoint("tcp://127.0.0.1:49200");
  assert(ep.has_value() && ep->host == "127.0.0.1" && ep->port == 49200);
  assert(!rigmesh::parse_endpoint("127.0.0.1:0").has_value());
  assert(!rigmesh::parse_endpoint("badhost").has_value());

  // PCM scaling and clamping.
  std::vector<int16_t> samples = {1000, -1000, 30000, -30000};
  rigmesh::scale_pcm_s16le(samples, 50);
  assert(samples[0] == 500 && samples[1] == -500);
  rigmesh::scale_pcm_s16le(samples, 200);
  assert(samples[0] == 1000 && samples[2] == 30000);
  rigmesh::scale_pcm_s16le(samples, 0);
  assert(samples[0] == 0 && samples[2] == 0);

  // SpeakerMixer: additive multi-speaker mixing, saturation, unequal lengths, queue cap, clear.
  {
    rigmesh::SpeakerMixer mixer;
    const std::vector<int16_t> s1 = {1000, 20000, -25000, 500};
    const std::vector<int16_t> s2 = {2000, 20000, -20000};
    mixer.push(1, s1.data(), s1.size());
    mixer.push(2, s2.data(), s2.size());
    assert(mixer.active_streams() == 2);
    auto mixed = mixer.mix_available(100);
    assert(mixed.size() == 4); // mixed simultaneously (max len), NOT concatenated (7)
    assert(mixed[0] == 3000);
    assert(mixed[1] == 32767);  // positive clamp
    assert(mixed[2] == -32768); // negative clamp
    assert(mixed[3] == 500);    // tail of longer speaker preserved
    assert(mixer.active_streams() == 0);

    // Volume scaling applied to summed signal; 0% drains queues to silence.
    mixer.push(1, s1.data(), 2);
    mixer.push(2, s2.data(), 2);
    auto half = mixer.mix_available(50);
    assert(half.size() == 2 && half[0] == 1500 && half[1] == 20000);
    mixer.push(1, s1.data(), 2);
    auto silent = mixer.mix_available(0);
    assert(silent.size() == 2 && silent[0] == 0 && silent[1] == 0);
    assert(mixer.active_streams() == 0);

    // Per-speaker queue depth capped at kMaxQueuedSamplesPerSpeaker (100ms).
    std::vector<int16_t> huge(rigmesh::kMaxQueuedSamplesPerSpeaker + 500, 123);
    mixer.push(7, huge.data(), huge.size());
    auto capped = mixer.mix_available(100, rigmesh::kMaxQueuedSamplesPerSpeaker + 500);
    assert(capped.size() == rigmesh::kMaxQueuedSamplesPerSpeaker);
    mixer.push(7, s1.data(), s1.size());
    mixer.clear();
    assert(mixer.active_streams() == 0);
  }

  // Active channel selection rules.
  assert(rigmesh::active_channel(true, false, false, true, true, false, false) == 'p');
  assert(rigmesh::active_channel(true, false, false, true, true, false, true) == 't');
  assert(rigmesh::active_channel(true, false, false, true, true, true, true) == 'r');
  assert(rigmesh::active_channel(false, false, false, true, true, false, false) == 0);
  assert(rigmesh::active_channel(true, true, false, true, true, false, false) == 0);
  assert(rigmesh::active_channel(true, false, true, true, true, false, false) == 0);

  // Extended GameState fields.
  auto gs = region::parse_state(
      R"({"v":1,"gen":3,"me":"100000000000000001","hear":{"100000000000000002":75},"muffle":{"100000000000000002":65},"radio_hear":{"100000000000000003":100},"mode":"whisper","radio_freq":"150 kHz","speak":1,"talk":1,"radio_talk":1,"self_mute":1,"self_deaf":0,"in_game_volume":120})");
  assert(gs.has_value());
  assert(gs->mode == "whisper");
  assert(gs->radio_freq == "150 kHz");
  assert(gs->radio_talk);
  assert(gs->muffle.at(100000000000000002ULL) == 65);
  assert(gs->radio_hear.at(100000000000000003ULL) == 100);
  assert(gs->self_mute.has_value() && *gs->self_mute);
  assert(gs->self_deaf.has_value() && !*gs->self_deaf);
  assert(gs->in_game_volume.has_value() && *gs->in_game_volume == 120);

  // Rigmesh-only token (no Discord application_id/access_token required).
  auto rt = region::parse_token(
      R"({"v":1,"server":"tdm","expires_in":300,"transport":"rigmesh","rigmesh_url":"tcp://127.0.0.1:49200","rigmesh_token":"0123456789abcdef0123456789abcdef","rigmesh_user":"100000000000000001"})");
  assert(rt.has_value());
  assert(rt->transport == "rigmesh");
  assert(rt->rigmesh_url == "tcp://127.0.0.1:49200");
  assert(rt->rigmesh_user == "100000000000000001");

  // Missing rigmesh fields rejected for rigmesh transport.
  assert(!region::parse_token(R"({"v":1,"server":"tdm","expires_in":300,"transport":"rigmesh"})").has_value());

  // Transport control line.
  assert(controls::transport_event("rigmesh") == "C13V 2 transport rigmesh");

  // IMA-ADPCM codec: silence, 1 kHz sine wave SNR + 4x bandwidth reduction, odd counts,
  // RMAD v1 framing roundtrip, malformed rejection, and SpeakerMixer integration.
  {
    rigmesh::ImaAdpcmState enc;
    std::vector<int16_t> silence(rigmesh::kFrameSamples10ms, 0);
    auto sil_enc = rigmesh::encode_ima_adpcm(silence.data(), silence.size(), enc);
    assert(sil_enc.size() == rigmesh::kImaAdpcmHeaderSize + silence.size() / 2);
    auto sil_dec = rigmesh::decode_ima_adpcm(sil_enc, silence.size());
    assert(sil_dec.has_value() && sil_dec->size() == silence.size());
    for (int16_t s : *sil_dec) assert(s == 0);

    // 480-sample 10ms 1 kHz sine wave @ 48 kHz: 960B S16LE -> 244B ADPCM (240B nibble payload = 192 kbps).
    std::vector<int16_t> sine(rigmesh::kFrameSamples10ms * 2);
    for (std::size_t i = 0; i < sine.size(); ++i) {
      sine[i] = static_cast<int16_t>(16000.0 * std::sin(2.0 * 3.14159265358979323846 * 1000.0 * i / 48000.0));
    }
    enc.reset();
    // Frame 0 warms up step_index from 0; measure steady-state SNR on frame 1 (like real audio).
    auto warm_adpcm = rigmesh::encode_ima_adpcm(sine.data(), rigmesh::kFrameSamples10ms, enc);
    assert(warm_adpcm.size() == 244);
    auto adpcm = rigmesh::encode_ima_adpcm(sine.data() + rigmesh::kFrameSamples10ms, rigmesh::kFrameSamples10ms, enc);
    assert(adpcm.size() == 244); // 4B state header + 240B nibbles
    assert(adpcm.size() * 4 <= rigmesh::kFrameSamples10ms * sizeof(int16_t) + 16);

    rigmesh::RmadHeader ah;
    ah.codec = rigmesh::kCodecImaAdpcm;
    ah.channels = 1;
    ah.stream_id = 99;
    ah.seq = 1;
    ah.sample_rate = 48000;
    ah.frame_count = static_cast<uint16_t>(rigmesh::kFrameSamples10ms);
    auto armad = rigmesh::encode_rmad(ah, adpcm);
    assert(armad.has_value());
    auto awire = rigmesh::make_wire_frame('p', *armad);
    assert(awire.has_value());
    std::string abuf = *awire;
    bool aerr = false;
    auto af = rigmesh::take_wire_frame(abuf, aerr);
    assert(!aerr && af.has_value());
    auto adec_rmad = rigmesh::decode_rmad(af->rmad);
    assert(adec_rmad.has_value() && adec_rmad->first.codec == rigmesh::kCodecImaAdpcm);
    auto adpcm_decoded = rigmesh::decode_ima_adpcm(adec_rmad->second, adec_rmad->first.frame_count);
    assert(adpcm_decoded.has_value() && adpcm_decoded->size() == rigmesh::kFrameSamples10ms);

    double sig_pow = 0.0, err_pow = 0.0;
    for (std::size_t i = 0; i < rigmesh::kFrameSamples10ms; ++i) {
      const double s = static_cast<double>(sine[rigmesh::kFrameSamples10ms + i]);
      const double e = s - static_cast<double>((*adpcm_decoded)[i]);
      sig_pow += s * s;
      err_pow += e * e;
    }
    const double snr_db = 10.0 * std::log10(sig_pow / (err_pow + 1e-9));
    std::printf("IMA-ADPCM 1kHz steady-state SNR: %.2f dB (244B/960B)\n", snr_db);
    assert(snr_db > 25.0);

    // Odd sample count + extreme saturation clamps.
    std::vector<int16_t> odd = {32767, -32768, 12345};
    enc.reset();
    auto odd_enc = rigmesh::encode_ima_adpcm(odd.data(), odd.size(), enc);
    assert(odd_enc.size() == rigmesh::kImaAdpcmHeaderSize + 2);
    auto odd_dec = rigmesh::decode_ima_adpcm(odd_enc, odd.size());
    assert(odd_dec.has_value() && odd_dec->size() == 3);

    // Malformed payloads rejected.
    assert(!rigmesh::decode_ima_adpcm(std::string("abc", 3)).has_value());
    std::string bad_idx(8, '\0');
    bad_idx[2] = 89; // step_index > 88
    assert(!rigmesh::decode_ima_adpcm(bad_idx).has_value());
    assert(!rigmesh::decode_ima_adpcm(odd_enc, 10).has_value()); // fewer bytes than expected_frames

    // Decoded ADPCM streams mix cleanly in SpeakerMixer.
    rigmesh::SpeakerMixer mixer;
    mixer.push(1, adpcm_decoded->data(), 4);
    mixer.push(2, sil_dec->data(), 4);
    auto mixed = mixer.mix_available(100);
    assert(mixed.size() == 4 && mixed[0] == (*adpcm_decoded)[0] && mixed[3] == (*adpcm_decoded)[3]);
  }

  std::puts("rigmesh voice tests: OK");
  return 0;
}

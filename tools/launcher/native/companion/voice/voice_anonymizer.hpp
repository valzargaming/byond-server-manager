#pragma once

// ============================================================================
// Civ13 Real-Time Voice Anonymizer & Modulation Engine (Header-Only C++20)
// ============================================================================
// Architecture: Dual-Band Source-Filter LPC/LSF-Warped + GCI-Locked Residual
//               TD-PSOLA Engine.
//
// Design targets:
//   - Sample rate:     48,000 Hz primary (mono or interleaved stereo in-place).
//   - Latency:         10.625 ms algorithmic delay at 48 kHz (510 samples),
//                      0.0 ms extra framing delay on 10 ms (480) / 20 ms (960)
//                      callbacks (4 / 8 exact 2.5 ms subframes).
//   - CPU budget:      < 0.08 ms mean per 10 ms frame (> 120x faster than
//                      real-time on desktop x64), zero heap allocations.
//   - Anonymization:   Decouples F0 pitch from vocal-tract length (VTL) using
//                      a strictly monotonic all-pass conformal + 2nd/3rd-order
//                      biometric harmonic LSF diffeomorphism (zero pole
//                      bunching, zero ringing, resistant to linear resampling
//                      inversion, full anonymization of whispered speech, and
//                      crisp unvoiced sibilant /s/, /sh/, /t/ preservation).
//   - Speaker adapt:   Slowly tracks each speaker's speaking median F0 so both
//                      low male and high female voices converge naturally into
//                      any selected persona register while preserving 100% of
//                      natural intonation, inflection, laughter, and emotion.
//   - Compatibility:   Drop-in for civ13-voice.exe (WASAPI 48 kHz mono S16LE &
//                      Discord Social SDK UserAudioCapturedCallback in-place).
// ============================================================================

#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>

namespace civ13::voice {

enum class PresetId : uint8_t {
    Off = 0,
    RaiderDeep,
    RaiderCrisp,
    NeutralAnon,
    Veteran,
    Scout,
    CommsMask,
    Custom,
    Officer,
    Medic,
    Partisan,
    Nomad,
};

struct AnonymizerParams {
    bool enabled = false;

    // Pitch control:
    // If anchor_strength > 0, target F0 adapts speaker median F0 toward
    // target_f0_hz; pitch_semitones adds a direct shift on top.
    float target_f0_hz = 150.0f;
    float anchor_strength = 0.75f;  // [0, 1]
    float pitch_semitones = 0.0f;   // extra fixed semitone shift
    float min_pitch_ratio = 0.56f;  // ~ -10.0 st floor
    float max_pitch_ratio = 1.72f;  // ~ +9.4 st ceiling

    // Strictly monotonic conformal all-pass + non-linear biometric LSF warp:
    //   - vtl_scale: vocal-tract frequency ratio (< 1.0 deeper, > 1.0 smaller)
    //   - vtl_pitch_coupling: allometric coupling of adaptive pitch into VTL
    //   - nl_sin2, nl_sin3: 2nd & 3rd harmonic non-linear vocal-tract curvature
    //     (bounded |2*nl_sin2| + |3*nl_sin3| <= 0.28 -> guaranteed diffeomorphism,
    //      shifts F1/F2/F3 by distinct ratios so linear resampling cannot undo!)
    float vtl_scale = 1.0f;
    float vtl_pitch_coupling = 0.24f;
    float nl_sin2 = 0.0f;
    float nl_sin3 = 0.0f;

    // Timbre & optional tactical comms finish:
    float spectral_tilt_delta = 0.0f; // [-0.035, +0.035] de-emphasis tilt shift
    float warmth_db = 0.0f;           // low shelf (~220 Hz)
    float presence_db = 0.0f;         // presence bell (~2.8 kHz)
    float air_gain = 1.0f;            // 10-24 kHz brilliance/sibilant preservation gain
    float comms_mix = 0.0f;           // 0 = clean natural; >0 = ARC Raiders field helmet comms

    // Stability & silence floor:
    float noise_gate_floor = 0.14f;    // soft floor gain during non-speech pauses [0.05, 1.0]
    float lpc_bandwidth_gamma = 0.990f; // analysis pole damping
    float syn_bandwidth_gamma = 0.990f; // synthesis pole regularization (prevents ringing!)
};

inline const char* preset_name(PresetId id) noexcept {
    switch (id) {
        case PresetId::Off:         return "off";
        case PresetId::RaiderDeep:  return "raider_deep";
        case PresetId::RaiderCrisp: return "raider_crisp";
        case PresetId::NeutralAnon: return "neutral_anon";
        case PresetId::Veteran:     return "veteran";
        case PresetId::Scout:       return "scout";
        case PresetId::CommsMask:   return "comms_mask";
        case PresetId::Custom:      return "custom";
        case PresetId::Officer:     return "officer";
        case PresetId::Medic:       return "medic";
        case PresetId::Partisan:    return "partisan";
        case PresetId::Nomad:       return "nomad";
    }
    return "off";
}

inline AnonymizerParams make_preset(PresetId id) noexcept {
    AnonymizerParams p{};
    switch (id) {
        case PresetId::Off:
            p.enabled = false;
            return p;

        case PresetId::RaiderDeep:
            p.enabled = true;
            p.target_f0_hz = 104.0f;
            p.anchor_strength = 0.80f;
            p.pitch_semitones = 0.0f;
            p.vtl_scale = 0.83f;
            p.vtl_pitch_coupling = 0.24f;
            p.nl_sin2 = -0.055f;
            p.nl_sin3 = 0.045f;
            p.spectral_tilt_delta = 0.018f;
            p.warmth_db = 1.8f;
            p.presence_db = 1.0f;
            p.air_gain = 0.96f;
            p.comms_mix = 0.0f;
            return p;

        case PresetId::RaiderCrisp:
            p.enabled = true;
            p.target_f0_hz = 196.0f;
            p.anchor_strength = 0.78f;
            p.pitch_semitones = 0.0f;
            p.vtl_scale = 1.16f;
            p.vtl_pitch_coupling = 0.24f;
            p.nl_sin2 = 0.055f;
            p.nl_sin3 = -0.045f;
            p.spectral_tilt_delta = -0.016f;
            p.warmth_db = -1.2f;
            p.presence_db = 1.4f;
            p.air_gain = 1.04f;
            p.comms_mix = 0.0f;
            return p;

        case PresetId::NeutralAnon:
            p.enabled = true;
            p.target_f0_hz = 152.0f;
            p.anchor_strength = 0.85f;
            p.pitch_semitones = 0.0f;
            p.vtl_scale = 1.00f;
            p.vtl_pitch_coupling = 0.30f;
            // Distinct non-linear F1/F2/F3 biometric reshaper even near VTL=1.0
            p.nl_sin2 = -0.065f;
            p.nl_sin3 = 0.050f;
            p.spectral_tilt_delta = 0.0f;
            p.warmth_db = 0.3f;
            p.presence_db = 0.8f;
            p.air_gain = 1.00f;
            p.comms_mix = 0.0f;
            return p;

        case PresetId::Veteran:
            p.enabled = true;
            p.target_f0_hz = 114.0f;
            p.anchor_strength = 0.74f;
            p.pitch_semitones = -0.5f;
            p.vtl_scale = 0.87f;
            p.vtl_pitch_coupling = 0.22f;
            p.nl_sin2 = -0.060f;
            p.nl_sin3 = 0.040f;
            p.spectral_tilt_delta = 0.020f;
            p.warmth_db = 2.0f;
            p.presence_db = 1.2f;
            p.air_gain = 0.94f;
            p.comms_mix = 0.0f;
            return p;

        case PresetId::Scout:
            p.enabled = true;
            p.target_f0_hz = 178.0f;
            p.anchor_strength = 0.74f;
            p.pitch_semitones = 0.5f;
            p.vtl_scale = 1.11f;
            p.vtl_pitch_coupling = 0.22f;
            p.nl_sin2 = 0.050f;
            p.nl_sin3 = -0.045f;
            p.spectral_tilt_delta = -0.015f;
            p.warmth_db = -0.8f;
            p.presence_db = 1.5f;
            p.air_gain = 1.04f;
            p.comms_mix = 0.0f;
            return p;

        case PresetId::CommsMask:
            p.enabled = true;
            p.target_f0_hz = 126.0f;
            p.anchor_strength = 0.76f;
            p.pitch_semitones = 0.0f;
            p.vtl_scale = 0.89f;
            p.vtl_pitch_coupling = 0.24f;
            p.nl_sin2 = -0.055f;
            p.nl_sin3 = 0.045f;
            p.spectral_tilt_delta = 0.010f;
            p.warmth_db = -0.8f;
            p.presence_db = 2.2f;
            p.air_gain = 0.82f;
            p.comms_mix = 0.36f;
            return p;

        case PresetId::Custom:
            p.enabled = true;
            return p;

        case PresetId::Officer:
            p.enabled = true;
            p.target_f0_hz = 122.0f;
            p.anchor_strength = 0.78f;
            p.vtl_scale = 0.92f;
            p.vtl_pitch_coupling = 0.22f;
            p.nl_sin2 = -0.045f;
            p.nl_sin3 = 0.038f;
            p.spectral_tilt_delta = 0.012f;
            p.warmth_db = 1.4f;
            p.presence_db = 1.8f;
            p.air_gain = 1.00f;
            return p;

        case PresetId::Medic:
            p.enabled = true;
            p.target_f0_hz = 162.0f;
            p.anchor_strength = 0.78f;
            p.vtl_scale = 1.05f;
            p.vtl_pitch_coupling = 0.24f;
            p.nl_sin2 = 0.045f;
            p.nl_sin3 = -0.038f;
            p.spectral_tilt_delta = -0.008f;
            p.warmth_db = 0.6f;
            p.presence_db = 1.2f;
            p.air_gain = 1.02f;
            return p;

        case PresetId::Partisan:
            p.enabled = true;
            p.target_f0_hz = 96.0f;
            p.anchor_strength = 0.82f;
            p.vtl_scale = 0.82f;
            p.vtl_pitch_coupling = 0.24f;
            p.nl_sin2 = -0.068f;
            p.nl_sin3 = 0.048f;
            p.spectral_tilt_delta = 0.022f;
            p.warmth_db = 2.2f;
            p.presence_db = 1.0f;
            p.air_gain = 0.92f;
            return p;

        case PresetId::Nomad:
            p.enabled = true;
            p.target_f0_hz = 192.0f;
            p.anchor_strength = 0.76f;
            p.vtl_scale = 1.14f;
            p.vtl_pitch_coupling = 0.24f;
            p.nl_sin2 = 0.058f;
            p.nl_sin3 = -0.042f;
            p.spectral_tilt_delta = -0.014f;
            p.warmth_db = -0.6f;
            p.presence_db = 1.6f;
            p.air_gain = 1.05f;
            return p;
    }
    return p;
}

// Deterministic per-round / per-character anonymous voice generator
inline AnonymizerParams make_seeded_params(uint64_t seed) noexcept {
    auto next_u32 = [&seed]() noexcept -> uint32_t {
        seed += 0x9E3779B97F4A7C15ULL;
        uint64_t z = seed;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9ULL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBULL;
        return static_cast<uint32_t>(z ^ (z >> 31));
    };
    auto next_f = [&next_u32]() noexcept -> float {
        return static_cast<float>(next_u32() & 0x00FFFFFFU) / static_cast<float>(0x01000000U);
    };

    AnonymizerParams p = make_preset(PresetId::NeutralAnon);
    p.target_f0_hz = 104.0f + next_f() * 96.0f; // [104, 200] Hz
    p.anchor_strength = 0.78f;
    // Non-trivial vocal tract shift away from 1.0, safely within natural human bounds
    const float vtl_mag = 0.08f + next_f() * 0.09f;
    const float vtl_sign = (next_u32() & 1U) ? 1.0f : -1.0f;
    p.vtl_scale = 1.0f + vtl_sign * vtl_mag;
    p.vtl_pitch_coupling = 0.24f;
    const float s2_sign = (next_u32() & 1U) ? 1.0f : -1.0f;
    p.nl_sin2 = s2_sign * (0.040f + next_f() * 0.030f);
    p.nl_sin3 = -s2_sign * (0.030f + next_f() * 0.020f);
    p.spectral_tilt_delta = (next_f() - 0.5f) * 0.030f;
    p.warmth_db = (next_f() - 0.5f) * 2.4f;
    p.presence_db = 0.4f + next_f() * 1.4f;
    p.comms_mix = 0.0f;
    return p;
}

// Resolves unified wire preset IDs (0=Off, 1-6=Raider/Comms, 7=Seeded, 8-11=Civ13 roles).
inline AnonymizerParams make_preset_by_id(int preset_id, uint32_t seed = 4242) noexcept {
    if (preset_id == 7) {
        return make_seeded_params(static_cast<uint64_t>(seed));
    }
    if (preset_id < 0 || preset_id > 11) {
        return make_preset(PresetId::Off);
    }
    return make_preset(static_cast<PresetId>(preset_id));
}

class VoiceAnonymizer {
public:
    static constexpr int kSampleRate48k = 48000;
    static constexpr int kSampleRate24k = 24000;
    static constexpr int kSampleRateYin = 8000;  // 24k / 3

    static constexpr int kHbTaps = 31;           // 31-tap linear-phase half-band FIR
    static constexpr int kHbHalf = 15;           // exact 15-sample delay at 48 kHz
    static constexpr int kHbPairs = 8;           // 8 symmetric odd-offset MACs

    static constexpr int kSubframe24k = 60;      // 2.5 ms at 24 kHz (120 @ 48 kHz)
    static constexpr int kSubframe48k = 120;     // divides 480 (10ms) & 960 (20ms) evenly
    static constexpr int kVtDelaySubframes = 5;  // D_VT = 300 samples @ 24k (12.5 ms)
    static constexpr int kVtDelay24k = kVtDelaySubframes * kSubframe24k; // 300
    static constexpr int kFifoSlots = kVtDelaySubframes - 1; // exact 4-subframe alignment
    // Exact algorithmic latency at 48 kHz: 15 + 2*(300 - 60) + 15 = 510 samples = 10.625 ms
    static constexpr int kLatencySamples48k = kHbHalf + 2 * (kVtDelay24k - kSubframe24k) + kHbHalf;
    static constexpr int kAirDelay48k = kLatencySamples48k - kHbHalf; // 495

    static constexpr int kLpcOrder = 24;
    static constexpr int kLpcHalf = kLpcOrder / 2; // 12
    static constexpr int kLpcWin24k = 360;         // 15 ms Hann window @ 24 kHz
    static constexpr int kLsfGrid = 192;

    static constexpr int kRingSize = 2048;
    static constexpr int kRingMask = kRingSize - 1;
    static constexpr int kMaxHalfW = 160;
    static constexpr int kHannLutSize = 512;

    static constexpr int kYinRingSize = 512;
    static constexpr int kYinRingMask = kYinRingSize - 1;
    static constexpr int kYinWin = 128;          // 16 ms @ 8 kHz
    static constexpr int kYinTauMin = 18;        // 444 Hz
    static constexpr int kYinTauMax = 124;       // 64.5 Hz

    static constexpr float kPi = 3.14159265358979323846f;
    static constexpr float kPreEmph = 0.92f;

    struct Telemetry {
        float detected_f0_hz = 0.0f;
        float speaker_median_f0_hz = 150.0f;
        float effective_pitch_ratio = 1.0f;
        float effective_vtl_scale = 1.0f;
        float voicing_prob = 0.0f;
        float input_rms_db = -90.0f;
        float noise_floor_db = -60.0f;
        uint32_t lsf_fallback_count = 0;
        uint32_t syn_reset_count = 0;
    };

    VoiceAnonymizer() noexcept {
        init_tables();
        reset();
    }

    void set_preset(PresetId id) noexcept {
        preset_id_ = id;
        set_params(make_preset(id));
    }

    void set_params(const AnonymizerParams& params) noexcept {
        target_params_ = params;
        if (!params_initialized_) {
            active_params_ = params;
            params_initialized_ = true;
            update_post_filters(active_params_);
        }
    }

    PresetId preset() const noexcept { return preset_id_; }
    const AnonymizerParams& params() const noexcept { return target_params_; }
    const Telemetry& telemetry() const noexcept { return telemetry_; }

    static constexpr int algorithmic_latency_samples_48k() noexcept {
        return kLatencySamples48k;
    }
    static constexpr float algorithmic_latency_ms() noexcept {
        return static_cast<float>(kLatencySamples48k) * 1000.0f / static_cast<float>(kSampleRate48k);
    }

    void reset() noexcept {
        hb_in_buf_.fill(0.0f);
        hb_in_pos_ = 0;
        hb_out_buf_.fill(0.0f);
        hb_out_pos_ = 0;
        air_delay_buf_.fill(0.0f);
        air_delay_pos_ = 0;

        hpf_x1_ = hpf_x2_ = hpf_y1_ = hpf_y2_ = 0.0f;
        pre_x1_ = 0.0f;
        de_y1_ = 0.0f;
        dc_x1_ = dc_y1_ = 0.0f;

        vt_in_ring_.fill(0.0f);
        pre_ring_.fill(0.0f);
        res_ring_.fill(0.0f);
        ola_ring_.fill(0.0f);
        write_pos_ = 0;
        subframe_counter_ = 0;

        yin_ring_.fill(0.0f);
        yin_write_ = 0;
        yin_decim_acc_ = 0.0f;
        yin_decim_cnt_ = 0;
        last_raw_f0_ = 0.0f;
        last_raw_voicing_ = 0.0f;

        inv_state_.fill(0.0);
        ref_state_.fill(0.0);
        syn_state_.fill(0.0);

        for (int i = 0; i < kLpcOrder; ++i) {
            const float w = kPi * static_cast<float>(i + 1) / static_cast<float>(kLpcOrder + 1);
            uniform_lsf_[i] = w;
            prev_lsf_in_[i] = w;
            prev_lsf_warp_[i] = w;
            prev_lsf_ref_[i] = w;
            cached_lsf_in_[i] = w;
            cached_lsf_warp_[i] = w;
            cached_lsf_ref_[i] = w;
        }
        prev_lpc_in_.fill(0.0);
        prev_lpc_warp_.fill(0.0);
        prev_lpc_ref_.fill(0.0);
        cached_lpc_in_.fill(0.0);

        for (auto& slot : subframe_fifo_) {
            slot.lsf_warp = prev_lsf_warp_;
            slot.lsf_ref = prev_lsf_ref_;
            slot.orig_rms = 0.0f;
            slot.voicing = 0.0f;
            slot.sibilance = 0.0f;
            slot.gate_gain = 1.0f;
            slot.tilt_mu = kPreEmph;
            slot.syn_gamma = 1.0f;
        }
        fifo_head_ = 0;

        marks_.fill(PitchMark{});
        mark_count_ = 0;
        mark_head_ = 0;
        last_gci_pos_ = 0;
        next_synth_pos_ = 0.0;
        gci_initialized_ = false;
        was_voiced_ = false;
        f0_hist_ = { 150.0f, 150.0f, 150.0f };
        f0_hist_idx_ = 0;
        smooth_t0_ = 160.0f;
        smooth_voicing_ = 0.0f;
        voicing_sample_env_ = 0.0f;
        speaker_f0_est_ = 150.0f;
        speaker_f0_updates_ = 0;
        smooth_pitch_ratio_ = 1.0f;
        smooth_vtl_scale_ = 1.0f;

        noise_floor_rms_ = 0.002f;
        gate_env_ = 1.0f;
        rms_gain_prev_ = 1.0f;
        lim_env_ = 1.0f;

        in_acc_48k_.fill(0.0f);
        in_acc_len_ = 0;
        out_q_48k_.fill(0.0f);
        out_q_rd_ = 0;
        out_q_wr_ = 0;
        out_q_cnt_ = 0;

        warmth_bq_.reset();
        presence_bq_.reset();
        comms_hp_bq_.reset();
        comms_lp_bq_.reset();
        comms_pk_bq_.reset();

        telemetry_ = Telemetry{};
        if (params_initialized_) {
            active_params_ = target_params_;
            update_post_filters(active_params_);
        }
    }

    // In-place mono float32 processing at 48 kHz (zero heap allocations).
    void process_mono_f32(float* samples, size_t count) noexcept {
        if (!samples || count == 0) {
            return;
        }
        if (!target_params_.enabled && !active_params_.enabled) {
            return;
        }

        if (in_acc_len_ == 0 && out_q_cnt_ == 0 && (count % kSubframe48k) == 0) {
            for (size_t offset = 0; offset < count; offset += kSubframe48k) {
                process_chunk_120_48k(samples + offset, samples + offset);
            }
            return;
        }

        size_t i = 0;
        while (i < count) {
            const size_t need = static_cast<size_t>(kSubframe48k - in_acc_len_);
            const size_t take = (std::min)(need, count - i);
            std::memcpy(in_acc_48k_.data() + in_acc_len_, samples + i, take * sizeof(float));
            in_acc_len_ += static_cast<int>(take);

            if (in_acc_len_ == kSubframe48k) {
                std::array<float, kSubframe48k> chunk_out{};
                process_chunk_120_48k(in_acc_48k_.data(), chunk_out.data());
                in_acc_len_ = 0;
                for (int k = 0; k < kSubframe48k; ++k) {
                    out_q_48k_[out_q_wr_] = chunk_out[k];
                    out_q_wr_ = (out_q_wr_ + 1) & 255;
                    ++out_q_cnt_;
                }
            }

            for (size_t k = 0; k < take; ++k) {
                if (out_q_cnt_ > 0) {
                    samples[i + k] = out_q_48k_[out_q_rd_];
                    out_q_rd_ = (out_q_rd_ + 1) & 255;
                    --out_q_cnt_;
                } else {
                    samples[i + k] = 0.0f;
                }
            }
            i += take;
        }
    }

    // In-place mono int16_t processing at 48 kHz (WASAPI / RigmeshTransport hook).
    void process_mono_i16(int16_t* samples, size_t count) noexcept {
        if (!samples || count == 0) {
            return;
        }
        if (!target_params_.enabled && !active_params_.enabled) {
            return;
        }
        constexpr float kToFloat = 1.0f / 32768.0f;
        constexpr float kToInt = 32767.0f;
        constexpr size_t kBlock = 480;
        std::array<float, kBlock> scratch{};

        size_t offset = 0;
        while (offset < count) {
            const size_t n = (std::min)(kBlock, count - offset);
            for (size_t i = 0; i < n; ++i) {
                scratch[i] = static_cast<float>(samples[offset + i]) * kToFloat;
            }
            process_mono_f32(scratch.data(), n);
            for (size_t i = 0; i < n; ++i) {
                const float clamped = std::clamp(scratch[i], -1.0f, 1.0f);
                const int v = static_cast<int>(std::lrintf(clamped * kToInt));
                samples[offset + i] = static_cast<int16_t>(std::clamp(v, -32768, 32767));
            }
            offset += n;
        }
    }

    // In-place interleaved int16_t hook matching Discord Social SDK
    // Discord_Client_UserAudioCapturedCallback(int16_t* data, uint64_t samplesPerChannel,
    //                                          int32_t sampleRate, uint64_t channels, void* userData)
    void process_interleaved_i16(int16_t* data, size_t samples_per_channel,
                                 int sample_rate, int channels) noexcept {
        if (!data || samples_per_channel == 0 || channels <= 0) {
            return;
        }
        if (!target_params_.enabled && !active_params_.enabled) {
            return;
        }
        if (channels == 1 && sample_rate == kSampleRate48k) {
            process_mono_i16(data, samples_per_channel);
            return;
        }
        if (sample_rate != kSampleRate48k) {
            return;
        }
        constexpr float kToFloat = 1.0f / 32768.0f;
        constexpr float kToInt = 32767.0f;
        const float inv_ch = 1.0f / static_cast<float>(channels);
        constexpr size_t kBlock = 480;
        std::array<float, kBlock> mono{};

        size_t offset = 0;
        while (offset < samples_per_channel) {
            const size_t n = (std::min)(kBlock, samples_per_channel - offset);
            for (size_t i = 0; i < n; ++i) {
                float sum = 0.0f;
                const size_t base = (offset + i) * static_cast<size_t>(channels);
                for (int c = 0; c < channels; ++c) {
                    sum += static_cast<float>(data[base + static_cast<size_t>(c)]);
                }
                mono[i] = sum * inv_ch * kToFloat;
            }
            process_mono_f32(mono.data(), n);
            for (size_t i = 0; i < n; ++i) {
                const float clamped = std::clamp(mono[i], -1.0f, 1.0f);
                const int16_t s = static_cast<int16_t>(
                    std::clamp(static_cast<int>(std::lrintf(clamped * kToInt)), -32768, 32767));
                const size_t base = (offset + i) * static_cast<size_t>(channels);
                for (int c = 0; c < channels; ++c) {
                    data[base + static_cast<size_t>(c)] = s;
                }
            }
            offset += n;
        }
    }

    // Exposed static helpers for C++ unit verification of LPC <-> LSF math
    static bool lpc_to_lsf_checked(const std::array<float, kLpcOrder>& lpc,
                                   const std::array<double, kLsfGrid + 1>& cos_grid,
                                   std::array<float, kLpcOrder>& lsf_out) noexcept {
        return lpc_to_lsf_impl(lpc, cos_grid, lsf_out);
    }

    static void lsf_to_lpc_static(const std::array<float, kLpcOrder>& lsf,
                                  std::array<float, kLpcOrder>& lpc_out) noexcept {
        lsf_to_lpc_impl(lsf, lpc_out);
    }

    const std::array<double, kLsfGrid + 1>& lsf_cos_grid() const noexcept { return lsf_cos_grid_; }

private:
    struct Biquad {
        float b0 = 1.0f, b1 = 0.0f, b2 = 0.0f;
        float a1 = 0.0f, a2 = 0.0f;
        float z1 = 0.0f, z2 = 0.0f;

        void reset() noexcept { z1 = z2 = 0.0f; }

        void set_identity() noexcept {
            b0 = 1.0f; b1 = b2 = a1 = a2 = 0.0f;
        }

        void set_low_shelf(float fs, float fc, float gain_db, float slope = 0.8f) noexcept {
            if (std::fabs(gain_db) < 0.05f) {
                set_identity();
                return;
            }
            const float A = std::pow(10.0f, gain_db / 40.0f);
            const float w0 = 2.0f * kPi * fc / fs;
            const float cw = std::cos(w0);
            const float sw = std::sin(w0);
            const float alpha = sw * 0.5f * std::sqrt((A + 1.0f / A) * (1.0f / slope - 1.0f) + 2.0f);
            const float two_sqrtA_alpha = 2.0f * std::sqrt(A) * alpha;
            const float a0 = (A + 1.0f) + (A - 1.0f) * cw + two_sqrtA_alpha;
            const float inv = 1.0f / a0;
            b0 = (A * ((A + 1.0f) - (A - 1.0f) * cw + two_sqrtA_alpha)) * inv;
            b1 = (2.0f * A * ((A - 1.0f) - (A + 1.0f) * cw)) * inv;
            b2 = (A * ((A + 1.0f) - (A - 1.0f) * cw - two_sqrtA_alpha)) * inv;
            a1 = (-2.0f * ((A - 1.0f) + (A + 1.0f) * cw)) * inv;
            a2 = ((A + 1.0f) + (A - 1.0f) * cw - two_sqrtA_alpha) * inv;
        }

        void set_peaking(float fs, float fc, float gain_db, float q) noexcept {
            if (std::fabs(gain_db) < 0.05f) {
                set_identity();
                return;
            }
            const float A = std::pow(10.0f, gain_db / 40.0f);
            const float w0 = 2.0f * kPi * fc / fs;
            const float cw = std::cos(w0);
            const float alpha = std::sin(w0) / (2.0f * q);
            const float a0 = 1.0f + alpha / A;
            const float inv = 1.0f / a0;
            b0 = (1.0f + alpha * A) * inv;
            b1 = (-2.0f * cw) * inv;
            b2 = (1.0f - alpha * A) * inv;
            a1 = (-2.0f * cw) * inv;
            a2 = (1.0f - alpha / A) * inv;
        }

        void set_highpass(float fs, float fc, float q = 0.70710678f) noexcept {
            const float w0 = 2.0f * kPi * fc / fs;
            const float cw = std::cos(w0);
            const float alpha = std::sin(w0) / (2.0f * q);
            const float a0 = 1.0f + alpha;
            const float inv = 1.0f / a0;
            b0 = (1.0f + cw) * 0.5f * inv;
            b1 = -(1.0f + cw) * inv;
            b2 = (1.0f + cw) * 0.5f * inv;
            a1 = (-2.0f * cw) * inv;
            a2 = (1.0f - alpha) * inv;
        }

        void set_lowpass(float fs, float fc, float q = 0.70710678f) noexcept {
            const float w0 = 2.0f * kPi * fc / fs;
            const float cw = std::cos(w0);
            const float alpha = std::sin(w0) / (2.0f * q);
            const float a0 = 1.0f + alpha;
            const float inv = 1.0f / a0;
            b0 = (1.0f - cw) * 0.5f * inv;
            b1 = (1.0f - cw) * inv;
            b2 = (1.0f - cw) * 0.5f * inv;
            a1 = (-2.0f * cw) * inv;
            a2 = (1.0f - alpha) * inv;
        }

        inline float process(float x) noexcept {
            const float y = b0 * x + z1;
            z1 = b1 * x - a1 * y + z2;
            z2 = b2 * x - a2 * y;
            return y;
        }
    };

    struct PitchMark {
        int64_t pos = 0;
        float period = 160.0f;
    };

    struct SubframeSlot {
        std::array<float, kLpcOrder> lsf_warp{};
        std::array<float, kLpcOrder> lsf_ref{};
        float orig_rms = 0.0f;
        float voicing = 0.0f;
        float sibilance = 0.0f;
        float gate_gain = 1.0f;
        float tilt_mu = kPreEmph;
        float syn_gamma = 1.0f;
    };

    static float bessel_i0(float x) noexcept {
        float sum = 1.0f;
        float term = 1.0f;
        const float half_x = 0.5f * x;
        for (int k = 1; k <= 18; ++k) {
            const float f = half_x / static_cast<float>(k);
            term *= f * f;
            sum += term;
        }
        return sum;
    }

    void init_tables() noexcept {
        // 1. 31-tap Kaiser-windowed linear-phase half-band FIR (beta = 6.5)
        constexpr float beta = 6.5f;
        const float inv_i0 = 1.0f / bessel_i0(beta);
        float odd_sum = 0.0f;
        for (int m = 0; m < kHbPairs; ++m) {
            const int d = 2 * m + 1;
            const float u = static_cast<float>(d) / static_cast<float>(kHbHalf);
            const float rad = (std::max)(0.0f, 1.0f - u * u);
            const float w = bessel_i0(beta * std::sqrt(rad)) * inv_i0;
            const float sinc = std::sin(0.5f * kPi * static_cast<float>(d)) / (kPi * static_cast<float>(d));
            hb_odd_[m] = sinc * w;
            odd_sum += 2.0f * hb_odd_[m];
        }
        const float norm = 0.5f / odd_sum;
        for (int m = 0; m < kHbPairs; ++m) {
            hb_odd_[m] *= norm;
        }

        // 2. 75 Hz 2nd-order Butterworth HPF at 24 kHz
        {
            const float w0 = 2.0f * kPi * 75.0f / static_cast<float>(kSampleRate24k);
            const float cw = std::cos(w0);
            const float alpha = std::sin(w0) / (2.0f * 0.70710678f);
            const float inv = 1.0f / (1.0f + alpha);
            hpf_b0_ = (1.0f + cw) * 0.5f * inv;
            hpf_b1_ = -(1.0f + cw) * inv;
            hpf_b2_ = (1.0f + cw) * 0.5f * inv;
            hpf_a1_ = (-2.0f * cw) * inv;
            hpf_a2_ = (1.0f - alpha) * inv;
        }

        // 3. 15 ms Hann analysis window for LPC (360 samples @ 24 kHz)
        for (int i = 0; i < kLpcWin24k; ++i) {
            lpc_win_[i] = 0.5f * (1.0f - std::cos(2.0f * kPi * static_cast<float>(i) /
                                                  static_cast<float>(kLpcWin24k - 1)));
        }

        // 4. LSF Chebyshev root-bracketing cosine grid (strictly decreasing from +1 to -1)
        constexpr double kPiD = 3.14159265358979323846;
        for (int i = 0; i <= kLsfGrid; ++i) {
            lsf_cos_grid_[i] = std::cos(kPiD * static_cast<double>(i) / static_cast<double>(kLsfGrid));
        }

        // 5. Half-Hann lookup table for zero-trig TD-PSOLA grain windowing
        //    hann_lut_[idx] = 0.5 * (1 + cos(pi * idx / kHannLutSize)), idx in [0, kHannLutSize]
        for (int i = 0; i <= kHannLutSize; ++i) {
            hann_lut_[i] = 0.5f * (1.0f + std::cos(kPi * static_cast<float>(i) /
                                                   static_cast<float>(kHannLutSize)));
        }
    }

    void update_post_filters(const AnonymizerParams& p) noexcept {
        warmth_bq_.set_low_shelf(static_cast<float>(kSampleRate48k), 220.0f, p.warmth_db, 0.75f);
        presence_bq_.set_peaking(static_cast<float>(kSampleRate48k), 2800.0f, p.presence_db, 1.1f);
        comms_hp_bq_.set_highpass(static_cast<float>(kSampleRate48k), 320.0f, 0.80f);
        comms_lp_bq_.set_lowpass(static_cast<float>(kSampleRate48k), 3900.0f, 0.85f);
        comms_pk_bq_.set_peaking(static_cast<float>(kSampleRate48k), 2200.0f, 4.5f, 1.6f);
    }

    void smooth_params_step() noexcept {
        constexpr float a = 0.18f;
        const bool was_enabled = active_params_.enabled;
        active_params_.enabled = target_params_.enabled;
        active_params_.target_f0_hz += a * (target_params_.target_f0_hz - active_params_.target_f0_hz);
        active_params_.anchor_strength += a * (target_params_.anchor_strength - active_params_.anchor_strength);
        active_params_.pitch_semitones += a * (target_params_.pitch_semitones - active_params_.pitch_semitones);
        active_params_.min_pitch_ratio = target_params_.min_pitch_ratio;
        active_params_.max_pitch_ratio = target_params_.max_pitch_ratio;
        active_params_.vtl_scale += a * (target_params_.vtl_scale - active_params_.vtl_scale);
        active_params_.vtl_pitch_coupling += a * (target_params_.vtl_pitch_coupling - active_params_.vtl_pitch_coupling);
        active_params_.nl_sin2 += a * (target_params_.nl_sin2 - active_params_.nl_sin2);
        active_params_.nl_sin3 += a * (target_params_.nl_sin3 - active_params_.nl_sin3);
        active_params_.spectral_tilt_delta += a * (target_params_.spectral_tilt_delta - active_params_.spectral_tilt_delta);
        active_params_.warmth_db += a * (target_params_.warmth_db - active_params_.warmth_db);
        active_params_.presence_db += a * (target_params_.presence_db - active_params_.presence_db);
        active_params_.air_gain += a * (target_params_.air_gain - active_params_.air_gain);
        active_params_.comms_mix += a * (target_params_.comms_mix - active_params_.comms_mix);
        active_params_.noise_gate_floor = target_params_.noise_gate_floor;
        active_params_.lpc_bandwidth_gamma = target_params_.lpc_bandwidth_gamma;
        active_params_.syn_bandwidth_gamma = target_params_.syn_bandwidth_gamma;

        if (!was_enabled && active_params_.enabled) {
            update_post_filters(active_params_);
        } else if (std::fabs(active_params_.warmth_db - target_params_.warmth_db) > 0.02f ||
                   std::fabs(active_params_.presence_db - target_params_.presence_db) > 0.02f) {
            update_post_filters(active_params_);
        }
    }

    inline void analyze_hb_sample(float x, float& lp_out, float& air_out) noexcept {
        hb_in_buf_[hb_in_pos_] = x;
        const int center = (hb_in_pos_ - kHbHalf) & 31;
        const float x_c = hb_in_buf_[center];
        float acc = 0.5f * x_c;
        for (int m = 0; m < kHbPairs; ++m) {
            const int d = 2 * m + 1;
            acc += hb_odd_[m] * (hb_in_buf_[(center + d) & 31] + hb_in_buf_[(center - d) & 31]);
        }
        hb_in_pos_ = (hb_in_pos_ + 1) & 31;
        lp_out = acc;
        air_out = x_c - acc;
    }

    inline void upsample_hb_sample(float y_24k, float& out_even, float& out_odd) noexcept {
        hb_out_buf_[hb_out_pos_] = y_24k;
        float even_acc = 0.0f;
        for (int m = 0; m < kHbPairs; ++m) {
            const float y_a = hb_out_buf_[(hb_out_pos_ - 7 + m) & 15];
            const float y_b = hb_out_buf_[(hb_out_pos_ - 8 - m) & 15];
            even_acc += hb_odd_[m] * (y_a + y_b);
        }
        out_even = 2.0f * even_acc;
        out_odd = hb_out_buf_[(hb_out_pos_ - 7) & 15];
        hb_out_pos_ = (hb_out_pos_ + 1) & 15;
    }

    void process_chunk_120_48k(const float* in_48k, float* out_48k) noexcept {
        smooth_params_step();

        std::array<float, kSubframe24k> in_24k{};
        std::array<float, kSubframe48k> air_delayed_48k{};

        for (int i = 0; i < kSubframe48k; ++i) {
            float lp = 0.0f;
            float air = 0.0f;
            analyze_hb_sample(in_48k[i], lp, air);

            air_delay_buf_[air_delay_pos_] = air;
            air_delayed_48k[i] = air_delay_buf_[(air_delay_pos_ - kAirDelay48k) & 1023];
            air_delay_pos_ = (air_delay_pos_ + 1) & 1023;

            if ((i & 1) == 0) {
                in_24k[i >> 1] = lp;
            }
        }

        std::array<float, kSubframe24k> out_24k{};
        float air_gate = 1.0f;
        process_subframe_24k(in_24k, out_24k, air_gate);

        const float air_scale = active_params_.air_gain * air_gate;
        const float comms_mix = active_params_.comms_mix;

        for (int k = 0; k < kSubframe24k; ++k) {
            float y_even = 0.0f;
            float y_odd = 0.0f;
            upsample_hb_sample(out_24k[k], y_even, y_odd);

            const float pair[2] = {
                y_even + air_delayed_48k[2 * k] * air_scale,
                y_odd + air_delayed_48k[2 * k + 1] * air_scale
            };

            for (int p = 0; p < 2; ++p) {
                float y = pair[p];
                y = warmth_bq_.process(y);
                y = presence_bq_.process(y);

                if (comms_mix > 0.001f) {
                    float c = comms_hp_bq_.process(y);
                    c = comms_lp_bq_.process(c);
                    c = comms_pk_bq_.process(c);
                    c = std::tanh(c * 1.65f) * 0.72f;
                    y = (1.0f - comms_mix) * y + comms_mix * c;
                }

                // Smooth soft-knee limiter (gentle knee from 0.78 -> 0.90 ceiling, zero sharp corners)
                const float ay = std::fabs(y);
                constexpr float kKnee = 0.78f;
                float desired_g = 1.0f;
                if (ay > kKnee) {
                    const float excess = ay - kKnee;
                    const float soft_out = kKnee + 0.13f * std::tanh(excess / 0.13f);
                    desired_g = soft_out / (ay + 1e-9f);
                }
                if (desired_g < lim_env_) {
                    lim_env_ += 0.35f * (desired_g - lim_env_); // ~0.1 ms smooth fast attack
                } else {
                    lim_env_ += 0.0005f * (desired_g - lim_env_); // ~42 ms smooth release
                }
                y *= lim_env_;
                if (std::fabs(y) > 0.90f) {
                    const float sgn = (y >= 0.0f) ? 1.0f : -1.0f;
                    y = sgn * (0.90f + 0.05f * std::tanh((std::fabs(y) - 0.90f) / 0.05f));
                }
                out_48k[2 * k + p] = y;
            }
        }
    }

    void process_subframe_24k(const std::array<float, kSubframe24k>& in_24k,
                              std::array<float, kSubframe24k>& out_24k,
                              float& air_gate_out) noexcept {
        // 1. Causal 75 Hz HPF + input energy + pre-emphasis + 8 kHz YIN decimation
        float energy_sum = 0.0f;
        float diff_energy = 0.0f;
        float prev_hp = vt_in_ring_[(write_pos_ - 1) & kRingMask];

        for (int i = 0; i < kSubframe24k; ++i) {
            const float x = in_24k[i];
            const float hp = hpf_b0_ * x + hpf_b1_ * hpf_x1_ + hpf_b2_ * hpf_x2_
                           - hpf_a1_ * hpf_y1_ - hpf_a2_ * hpf_y2_;
            hpf_x2_ = hpf_x1_; hpf_x1_ = x;
            hpf_y2_ = hpf_y1_; hpf_y1_ = hp;

            vt_in_ring_[write_pos_ & kRingMask] = hp;
            energy_sum += hp * hp;
            const float d = hp - prev_hp;
            diff_energy += d * d;
            prev_hp = hp;

            const float pre = hp - kPreEmph * pre_x1_;
            pre_x1_ = hp;
            pre_ring_[write_pos_ & kRingMask] = pre;

            yin_decim_acc_ += hp;
            if (++yin_decim_cnt_ == 3) {
                yin_ring_[yin_write_ & kYinRingMask] = yin_decim_acc_ * (1.0f / 3.0f);
                ++yin_write_;
                yin_decim_acc_ = 0.0f;
                yin_decim_cnt_ = 0;
            }
            ++write_pos_;
        }

        const bool analysis_tick = ((subframe_counter_ & 1U) == 0U);
        ++subframe_counter_;

        const float block_rms = std::sqrt(energy_sum / static_cast<float>(kSubframe24k) + 1e-12f);
        const float hf_ratio = std::sqrt((diff_energy + 1e-12f) / (energy_sum + 1e-12f));
        const float sibilance = std::clamp((hf_ratio - 0.95f) / 0.65f, 0.0f, 1.0f);

        // 2. Adaptive noise floor & soft gate
        if (block_rms < noise_floor_rms_) {
            noise_floor_rms_ += 0.06f * (block_rms - noise_floor_rms_);
        } else if (block_rms < noise_floor_rms_ * 2.5f) {
            noise_floor_rms_ += 0.0015f * (block_rms - noise_floor_rms_);
        }
        noise_floor_rms_ = std::clamp(noise_floor_rms_, 1e-4f, 0.04f);

        const float snr_lin = block_rms / (noise_floor_rms_ + 1e-6f);
        float target_gate = 1.0f;
        if (snr_lin < 2.2f) {
            const float t = std::clamp((snr_lin - 1.15f) / 1.05f, 0.0f, 1.0f);
            target_gate = active_params_.noise_gate_floor + (1.0f - active_params_.noise_gate_floor) * t * t;
        }
        if (target_gate > gate_env_) {
            gate_env_ += 0.45f * (target_gate - gate_env_);
        } else {
            gate_env_ += 0.04f * (target_gate - gate_env_);
        }

        telemetry_.input_rms_db = 20.0f * std::log10(block_rms + 1e-6f);
        telemetry_.noise_floor_db = 20.0f * std::log10(noise_floor_rms_ + 1e-6f);

        // 3. Fast 8 kHz YIN pitch & voicing analysis (every 5.0 ms = 200 Hz)
        if (analysis_tick) {
            float raw_f0 = 0.0f;
            float raw_voicing = 0.0f;
            if (snr_lin > 1.8f && block_rms > 0.0025f && sibilance < 0.75f) {
                estimate_pitch_yin(raw_f0, raw_voicing);
                raw_voicing *= (1.0f - 0.85f * sibilance);
            }
            last_raw_f0_ = raw_f0;
            last_raw_voicing_ = raw_voicing;
        }
        const float raw_f0 = last_raw_f0_;
        const float raw_voicing = last_raw_voicing_;

        if (raw_voicing > smooth_voicing_) {
            smooth_voicing_ += 0.55f * (raw_voicing - smooth_voicing_);
        } else {
            smooth_voicing_ += 0.30f * (raw_voicing - smooth_voicing_);
        }
        telemetry_.voicing_prob = smooth_voicing_;

        if (analysis_tick && raw_voicing > 0.58f && raw_f0 >= 65.0f && raw_f0 <= 420.0f) {
            f0_hist_[f0_hist_idx_] = raw_f0;
            f0_hist_idx_ = (f0_hist_idx_ + 1) % 3;
            const float med_f0 = median3(f0_hist_[0], f0_hist_[1], f0_hist_[2]);
            telemetry_.detected_f0_hz = med_f0;

            const float t0_meas = static_cast<float>(kSampleRate24k) / med_f0;
            if (!was_voiced_) {
                smooth_t0_ = t0_meas;
            } else {
                smooth_t0_ += 0.50f * (t0_meas - smooth_t0_);
            }

            if (raw_voicing > 0.70f) {
                const float alpha = (speaker_f0_updates_ < 10) ? 0.34f : 0.015f;
                if (speaker_f0_updates_ == 0) {
                    speaker_f0_est_ = med_f0;
                } else {
                    const float log_est = std::log(speaker_f0_est_);
                    const float log_new = std::log(med_f0);
                    speaker_f0_est_ = std::exp(log_est + alpha * (log_new - log_est));
                }
                if (speaker_f0_updates_ < 1000000) {
                    ++speaker_f0_updates_;
                }
            }
        }
        telemetry_.speaker_median_f0_hz = speaker_f0_est_;

        const float fixed_pitch_ratio = std::pow(2.0f, active_params_.pitch_semitones / 12.0f);
        float adaptive_ratio = 1.0f;
        if (active_params_.anchor_strength > 0.001f) {
            const float raw_anchor = active_params_.target_f0_hz / std::clamp(speaker_f0_est_, 70.0f, 360.0f);
            adaptive_ratio = std::pow(raw_anchor, active_params_.anchor_strength);
        }
        const float target_pitch_ratio = std::clamp(
            adaptive_ratio * fixed_pitch_ratio,
            active_params_.min_pitch_ratio,
            active_params_.max_pitch_ratio);
        smooth_pitch_ratio_ += 0.08f * (target_pitch_ratio - smooth_pitch_ratio_);

        const float target_vtl = std::clamp(
            active_params_.vtl_scale * std::pow(smooth_pitch_ratio_, active_params_.vtl_pitch_coupling),
            0.74f, 1.32f);
        smooth_vtl_scale_ += 0.08f * (target_vtl - smooth_vtl_scale_);

        telemetry_.effective_pitch_ratio = smooth_pitch_ratio_;
        telemetry_.effective_vtl_scale = smooth_vtl_scale_;

        // 4. Order-24 LPC -> LSF -> Conformal+Biometric Diffeomorphism Warp (200 Hz update rate)
        const bool is_warp_active =
            std::fabs(smooth_vtl_scale_ - 1.0f) > 0.004f ||
            std::fabs(active_params_.nl_sin2) > 0.002f ||
            std::fabs(active_params_.nl_sin3) > 0.002f;

        if (analysis_tick) {
            std::array<float, kLpcOrder> lpc_in_f{};
            std::array<float, kLpcOrder> lsf_in = prev_lsf_in_;
            std::array<float, kLpcOrder> lsf_warp = prev_lsf_warp_;
            std::array<float, kLpcOrder> lsf_ref = uniform_lsf_;

            const bool lpc_ok = compute_lpc_24(lpc_in_f);
            if (lpc_ok) {
                float g_pow = active_params_.lpc_bandwidth_gamma;
                for (int k = 0; k < kLpcOrder; ++k) {
                    lpc_in_f[k] *= g_pow;
                    g_pow *= active_params_.lpc_bandwidth_gamma;
                }
                if (lpc_to_lsf_impl(lpc_in_f, lsf_cos_grid_, lsf_in)) {
                    if (is_warp_active) {
                        const float speech_presence = std::clamp((snr_lin - 1.35f) / 1.45f, 0.0f, 1.0f);
                        const float sib_relax = 1.0f - 0.30f * sibilance;
                        const float warp_amount = speech_presence * sib_relax;
                        warp_lsf_diffeomorphism(lsf_in, warp_amount, lsf_warp);
                        // Exact conformal-Jacobian reference polynomial cancels parasitic +/-30 dB
                        // root-density spectral tilt while preserving true warped formants!
                        warp_lsf_diffeomorphism(uniform_lsf_, warp_amount, lsf_ref);
                    } else {
                        lsf_warp = lsf_in;
                        lsf_ref = uniform_lsf_;
                    }
                    lsf_to_lpc_d(lsf_in, cached_lpc_in_);
                } else {
                    ++telemetry_.lsf_fallback_count;
                    lsf_in = prev_lsf_in_;
                    lsf_warp = prev_lsf_warp_;
                    lsf_ref = prev_lsf_ref_;
                    lsf_to_lpc_d(lsf_in, cached_lpc_in_);
                }
            } else {
                lsf_in = uniform_lsf_;
                lsf_warp = uniform_lsf_;
                lsf_ref = uniform_lsf_;
                cached_lpc_in_.fill(0.0);
            }
            cached_lsf_in_ = lsf_in;
            cached_lsf_warp_ = lsf_warp;
            cached_lsf_ref_ = lsf_ref;
        }

        const auto& lpc_in = cached_lpc_in_;
        const auto& lsf_in = cached_lsf_in_;
        const auto& lsf_warp = cached_lsf_warp_;
        const auto& lsf_ref = cached_lsf_ref_;

        // 5. Inverse-filter the incoming 60 pre-emphasized samples with smooth per-sample
        //    interpolation prev_lpc_in_ -> lpc_mid -> lpc_in (zero subframe-edge micro-ticks!)
        const int64_t block_start = write_pos_ - kSubframe24k;
        {
            std::array<double, kLpcOrder> lpc_mid = lpc_in;
            if (analysis_tick) {
                std::array<float, kLpcOrder> lsf_mid{};
                for (int k = 0; k < kLpcOrder; ++k) {
                    lsf_mid[k] = 0.5f * (prev_lsf_in_[k] + lsf_in[k]);
                }
                lsf_to_lpc_d(lsf_mid, lpc_mid);
            }

            constexpr int kHalf = kSubframe24k / 2;
            constexpr double kInvHalf = 1.0 / static_cast<double>(kHalf);
            std::array<double, kLpcOrder> a_cur = prev_lpc_in_;
            std::array<double, kLpcOrder> a_step{};

            for (int k = 0; k < kLpcOrder; ++k) {
                a_step[k] = (lpc_mid[k] - prev_lpc_in_[k]) * kInvHalf;
            }
            for (int i = 0; i < kSubframe24k; ++i) {
                if (i == kHalf) {
                    a_cur = lpc_mid;
                    for (int k = 0; k < kLpcOrder; ++k) {
                        a_step[k] = (lpc_in[k] - lpc_mid[k]) * kInvHalf;
                    }
                }
                for (int k = 0; k < kLpcOrder; ++k) {
                    a_cur[k] += a_step[k];
                }
                const double x = static_cast<double>(pre_ring_[(block_start + i) & kRingMask]);
                double e = x;
                for (int k = 0; k < kLpcOrder; ++k) {
                    e += a_cur[k] * inv_state_[k];
                }
                for (int k = kLpcOrder - 1; k > 0; --k) {
                    inv_state_[k] = inv_state_[k - 1];
                }
                inv_state_[0] = x;
                res_ring_[(block_start + i) & kRingMask] = static_cast<float>(e);
            }
        }
        prev_lsf_in_ = lsf_in;
        prev_lpc_in_ = lpc_in;

        // 6. Push delayed synthesis slot (exact 4-subframe 1:1 alignment with inverse filter!)
        const int pop_idx = fifo_head_;
        const SubframeSlot syn_slot = subframe_fifo_[pop_idx];

        SubframeSlot new_slot{};
        new_slot.lsf_warp = lsf_warp;
        new_slot.lsf_ref = lsf_ref;
        new_slot.orig_rms = block_rms;
        new_slot.voicing = smooth_voicing_;
        new_slot.sibilance = sibilance;
        new_slot.gate_gain = gate_env_;
        new_slot.tilt_mu = std::clamp(kPreEmph + active_params_.spectral_tilt_delta, 0.85f, 0.96f);
        new_slot.syn_gamma = is_warp_active ? active_params_.syn_bandwidth_gamma : 1.0f;
        subframe_fifo_[pop_idx] = new_slot;
        fifo_head_ = (fifo_head_ + 1) % kFifoSlots;

        // 7. Advance GCI analysis marks up to write_pos_ - 18
        update_gci_marks();

        // 8. Causal GCI-locked residual TD-PSOLA synthesis
        const int64_t out_pos = write_pos_ - kVtDelay24k;
        const int64_t emit_end = out_pos + kSubframe24k;
        const bool is_voiced_now = (syn_slot.voicing > 0.32f) && (syn_slot.sibilance < 0.65f);
        const bool pitch_active = std::fabs(smooth_pitch_ratio_ - 1.0f) > 0.006f;

        if (!gci_initialized_ && write_pos_ >= kVtDelay24k) {
            // Start strictly ahead by kMaxHalfW so NO grain left tail is ever truncated at out_pos!
            next_synth_pos_ = static_cast<double>(out_pos + kMaxHalfW);
            gci_initialized_ = true;
        }

        if (is_voiced_now && !was_voiced_) {
            // Gentle forward-only onset phase lock strictly inside [out_pos + kMaxHalfW, emit_end + kMaxHalfW]
            const int64_t safe_lo = out_pos + kMaxHalfW;
            const int64_t onset_gci = find_nearest_mark_pos(safe_lo, emit_end + kMaxHalfW);
            if (onset_gci >= safe_lo && static_cast<double>(onset_gci) >= next_synth_pos_) {
                next_synth_pos_ = static_cast<double>(onset_gci);
            }
        }
        was_voiced_ = is_voiced_now;

        if (gci_initialized_ && write_pos_ >= kVtDelay24k) {
            const double synth_limit = static_cast<double>(emit_end + kMaxHalfW);
            const double safe_min = static_cast<double>(out_pos + kMaxHalfW);
            if (next_synth_pos_ < safe_min) {
                next_synth_pos_ = safe_min;
            }
            // Continuously synthesize grains whenever pitch shifting is active so the
            // equal-power voiced/unvoiced crossfade NEVER sees a cold/truncated grain edge!
            int safety = 0;
            while (next_synth_pos_ < synth_limit && safety < 24) {
                ++safety;
                const int64_t synth_center = static_cast<int64_t>(std::llround(next_synth_pos_));
                const PitchMark m = pick_analysis_mark(synth_center);
                const float t0 = std::clamp(m.period, 54.0f, 370.0f);
                const float ts = std::clamp(t0 / smooth_pitch_ratio_, 48.0f, 430.0f);

                if (pitch_active) {
                    const int max_right = static_cast<int>((std::min<int64_t>)(
                        kMaxHalfW, (std::max<int64_t>)(0, write_pos_ - 1 - m.pos)));
                    const int half_w = std::clamp(static_cast<int>(std::lrintf(0.95f * t0)), 32,
                                                  (std::max)(32, max_right));
                    const float gain = std::clamp(std::sqrt(ts / t0), 0.74f, 1.42f);
                    const float lut_scale = static_cast<float>(kHannLutSize) / static_cast<float>(half_w);

                    for (int d = -half_w + 1; d < half_w; ++d) {
                        const int64_t dst = synth_center + d;
                        const int lut_i = (std::min)(kHannLutSize,
                            static_cast<int>(static_cast<float>(std::abs(d)) * lut_scale));
                        const float win = hann_lut_[lut_i];
                        const float sample = res_ring_[(m.pos + d) & kRingMask];
                        ola_ring_[dst & kRingMask] += sample * win * gain;
                    }
                }
                next_synth_pos_ += static_cast<double>(ts);
            }
        }

        // 9. Equal-power voiced/unvoiced residual blend + per-sample interpolated pole-zero
        //    synthesis H(z) = A_ref(z) / A_warp(z) in double precision (ZERO subframe steps!)
        std::array<double, kLpcOrder> lpc_syn_mid{};
        std::array<double, kLpcOrder> lpc_syn_end{};
        std::array<double, kLpcOrder> lpc_ref_mid{};
        std::array<double, kLpcOrder> lpc_ref_end{};
        {
            std::array<float, kLpcOrder> lsf_syn_mid{};
            std::array<float, kLpcOrder> lsf_ref_mid{};
            for (int k = 0; k < kLpcOrder; ++k) {
                lsf_syn_mid[k] = 0.5f * (prev_lsf_warp_[k] + syn_slot.lsf_warp[k]);
                lsf_ref_mid[k] = 0.5f * (prev_lsf_ref_[k] + syn_slot.lsf_ref[k]);
            }
            lsf_to_lpc_d(lsf_syn_mid, lpc_syn_mid);
            lsf_to_lpc_d(syn_slot.lsf_warp, lpc_syn_end);
            lsf_to_lpc_d(lsf_ref_mid, lpc_ref_mid);
            lsf_to_lpc_d(syn_slot.lsf_ref, lpc_ref_end);

            if (syn_slot.syn_gamma < 0.9999f) {
                const double g = static_cast<double>(syn_slot.syn_gamma);
                double gp = g;
                for (int k = 0; k < kLpcOrder; ++k) {
                    lpc_syn_mid[k] *= gp;
                    lpc_syn_end[k] *= gp;
                    lpc_ref_mid[k] *= gp;
                    lpc_ref_end[k] *= gp;
                    gp *= g;
                }
            }
        }
        prev_lsf_warp_ = syn_slot.lsf_warp;
        prev_lsf_ref_ = syn_slot.lsf_ref;

        const float target_v = pitch_active
            ? std::clamp((syn_slot.voicing - 0.22f) / 0.45f, 0.0f, 1.0f) * (1.0f - 0.8f * syn_slot.sibilance)
            : 0.0f;

        std::array<float, kSubframe24k> y_raw{};
        float out_energy = 0.0f;

        constexpr int kHalf = kSubframe24k / 2;
        constexpr double kInvHalf = 1.0 / static_cast<double>(kHalf);
        std::array<double, kLpcOrder> ar_cur = prev_lpc_ref_;
        std::array<double, kLpcOrder> aw_cur = prev_lpc_warp_;
        std::array<double, kLpcOrder> ar_step{};
        std::array<double, kLpcOrder> aw_step{};
        for (int k = 0; k < kLpcOrder; ++k) {
            ar_step[k] = (lpc_ref_mid[k] - prev_lpc_ref_[k]) * kInvHalf;
            aw_step[k] = (lpc_syn_mid[k] - prev_lpc_warp_[k]) * kInvHalf;
        }

        for (int i = 0; i < kSubframe24k; ++i) {
            if (i == kHalf) {
                ar_cur = lpc_ref_mid;
                aw_cur = lpc_syn_mid;
                for (int k = 0; k < kLpcOrder; ++k) {
                    ar_step[k] = (lpc_ref_end[k] - lpc_ref_mid[k]) * kInvHalf;
                    aw_step[k] = (lpc_syn_end[k] - lpc_syn_mid[k]) * kInvHalf;
                }
            }
            for (int k = 0; k < kLpcOrder; ++k) {
                ar_cur[k] += ar_step[k];
                aw_cur[k] += aw_step[k];
            }

            const int64_t idx = out_pos + i;
            float e_raw = 0.0f;
            float e_psola = 0.0f;
            if (idx >= 0) {
                e_raw = res_ring_[idx & kRingMask];
                e_psola = ola_ring_[idx & kRingMask];
                ola_ring_[idx & kRingMask] = 0.0f;
            }

            voicing_sample_env_ += 0.045f * (target_v - voicing_sample_env_);
            double e_mix = static_cast<double>(e_raw);
            if (voicing_sample_env_ > 0.001f) {
                const float angle = 0.5f * kPi * voicing_sample_env_;
                e_mix = static_cast<double>(std::sin(angle) * e_psola + std::cos(angle) * e_raw);
            }

            // FIR numerator A_ref(z): exact conformal-Jacobian tilt compensation
            double e_comp = e_mix;
            for (int k = 0; k < kLpcOrder; ++k) {
                e_comp += ar_cur[k] * ref_state_[k];
            }
            for (int k = kLpcOrder - 1; k > 0; --k) {
                ref_state_[k] = ref_state_[k - 1];
            }
            ref_state_[0] = e_mix;

            // IIR denominator 1 / A_warp(z) in 53-bit double precision
            double y_pre_d = e_comp;
            for (int k = 0; k < kLpcOrder; ++k) {
                y_pre_d -= aw_cur[k] * syn_state_[k];
            }
            if (!std::isfinite(y_pre_d) || std::fabs(y_pre_d) > 24.0) {
                ++telemetry_.syn_reset_count;
                y_pre_d = std::isfinite(y_pre_d) ? std::clamp(y_pre_d, -24.0, 24.0) : 0.0;
                syn_state_.fill(0.0);
            }
            for (int k = kLpcOrder - 1; k > 0; --k) {
                syn_state_[k] = syn_state_[k - 1];
            }
            syn_state_[0] = y_pre_d;

            const float y_pre = static_cast<float>(y_pre_d);
            de_y1_ = y_pre + syn_slot.tilt_mu * de_y1_;
            const float dc_y = de_y1_ - dc_x1_ + 0.995f * dc_y1_;
            dc_x1_ = de_y1_;
            dc_y1_ = dc_y;

            y_raw[i] = dc_y;
            out_energy += dc_y * dc_y;
        }
        prev_lpc_warp_ = lpc_syn_end;
        prev_lpc_ref_ = lpc_ref_end;

        // 10. Smooth RMS energy matcher + soft noise gate
        const float syn_rms = std::sqrt(out_energy / static_cast<float>(kSubframe24k) + 1e-12f);
        float target_rms_gain = 1.0f;
        if (syn_slot.orig_rms > 0.001f && syn_rms > 0.0005f) {
            target_rms_gain = std::clamp(syn_slot.orig_rms / syn_rms, 0.22f, 2.50f);
        }
        const float end_gain = target_rms_gain * syn_slot.gate_gain;
        const float start_gain = rms_gain_prev_;
        const float step_g = (end_gain - start_gain) / static_cast<float>(kSubframe24k);

        for (int i = 0; i < kSubframe24k; ++i) {
            const float g = start_gain + step_g * static_cast<float>(i + 1);
            out_24k[i] = y_raw[i] * g;
        }
        rms_gain_prev_ = end_gain;
        air_gate_out = syn_slot.gate_gain;
    }

    // ------------------------------------------------------------------------
    // Vectorization-Friendly 8 kHz YIN / CMNDF Pitch Estimator
    // ------------------------------------------------------------------------
    void estimate_pitch_yin(float& f0_out, float& voicing_out) const noexcept {
        f0_out = 0.0f;
        voicing_out = 0.0f;
        if (yin_write_ < kYinWin + kYinTauMax + 2) {
            return;
        }

        // Copy contiguous window onto stack so MSVC /O2 auto-vectorizes the lag loop
        constexpr int kSpan = kYinWin + kYinTauMax;
        std::array<float, kSpan> ybuf{};
        const int64_t start = yin_write_ - kSpan;
        for (int i = 0; i < kSpan; ++i) {
            ybuf[i] = yin_ring_[(start + i) & kYinRingMask];
        }
        const float* cur = ybuf.data() + kYinTauMax;

        std::array<float, kYinTauMax + 2> cmndf{};
        cmndf[0] = 1.0f;
        float running_sum = 0.0f;

        for (int tau = 1; tau <= kYinTauMax; ++tau) {
            const float* shifted = cur - tau;
            float diff_sum = 0.0f;
            for (int j = 0; j < kYinWin; ++j) {
                const float d = cur[j] - shifted[j];
                diff_sum += d * d;
            }
            running_sum += diff_sum;
            cmndf[tau] = (running_sum > 1e-12f)
                ? (diff_sum * static_cast<float>(tau) / running_sum)
                : 1.0f;
        }

        const float prev_tau = smooth_t0_ / 3.0f;
        int best_tau = -1;
        float best_val = 1.0f;

        for (int tau = kYinTauMin; tau <= kYinTauMax - 1; ++tau) {
            if (cmndf[tau] < 0.16f) {
                while (tau + 1 <= kYinTauMax - 1 && cmndf[tau + 1] < cmndf[tau]) {
                    ++tau;
                }
                best_tau = tau;
                best_val = cmndf[tau];
                break;
            }
        }

        if (best_tau < 0) {
            for (int tau = kYinTauMin; tau <= kYinTauMax - 1; ++tau) {
                if (cmndf[tau] <= cmndf[tau - 1] && cmndf[tau] <= cmndf[tau + 1]) {
                    float score = cmndf[tau];
                    if (was_voiced_ && prev_tau >= kYinTauMin && prev_tau <= kYinTauMax) {
                        const float rel = std::fabs(static_cast<float>(tau) - prev_tau) / prev_tau;
                        if (rel < 0.22f) {
                            score -= 0.05f;
                        }
                    }
                    if (score < best_val) {
                        best_val = cmndf[tau];
                        best_tau = tau;
                    }
                }
            }
        }

        if (best_tau < kYinTauMin || best_val > 0.36f) {
            return;
        }

        if (was_voiced_ && prev_tau >= kYinTauMin && prev_tau <= kYinTauMax) {
            const float ratio = static_cast<float>(best_tau) / prev_tau;
            if ((ratio > 1.75f && ratio < 2.25f) || (ratio > 0.44f && ratio < 0.58f)) {
                const int lo = (std::max)(kYinTauMin, static_cast<int>(prev_tau * 0.85f));
                const int hi = (std::min)(kYinTauMax - 1, static_cast<int>(prev_tau * 1.15f));
                int alt_tau = -1;
                float alt_val = 1.0f;
                for (int t = lo; t <= hi; ++t) {
                    if (cmndf[t] < alt_val) {
                        alt_val = cmndf[t];
                        alt_tau = t;
                    }
                }
                if (alt_tau > 0 && alt_val < best_val + 0.09f && alt_val < 0.28f) {
                    best_tau = alt_tau;
                    best_val = alt_val;
                }
            }
        }

        float refined_tau = static_cast<float>(best_tau);
        if (best_tau > kYinTauMin && best_tau < kYinTauMax) {
            const float y0 = cmndf[best_tau - 1];
            const float y1 = cmndf[best_tau];
            const float y2 = cmndf[best_tau + 1];
            const float denom = 2.0f * (2.0f * y1 - y2 - y0);
            if (std::fabs(denom) > 1e-7f) {
                refined_tau += std::clamp((y0 - y2) / denom, -0.5f, 0.5f);
            }
        }

        f0_out = static_cast<float>(kSampleRateYin) / (std::max)(refined_tau, 10.0f);
        voicing_out = std::clamp(1.0f - best_val * 2.1f, 0.0f, 1.0f);
    }

    // ------------------------------------------------------------------------
    // Order-24 Autocorrelation + Levinson-Durbin LPC
    // ------------------------------------------------------------------------
    bool compute_lpc_24(std::array<float, kLpcOrder>& a_out) const noexcept {
        if (write_pos_ < kLpcWin24k) {
            return false;
        }
        std::array<float, kLpcWin24k> wsig{};
        const int64_t start = write_pos_ - kLpcWin24k;
        float e0 = 0.0f;
        for (int i = 0; i < kLpcWin24k; ++i) {
            const float s = pre_ring_[(start + i) & kRingMask] * lpc_win_[i];
            wsig[i] = s;
            e0 += s * s;
        }
        if (e0 < 1e-9f) {
            return false;
        }

        std::array<float, kLpcOrder + 1> r{};
        r[0] = e0 * 1.0002f;
        for (int lag = 1; lag <= kLpcOrder; ++lag) {
            float sum = 0.0f;
            const int lim = kLpcWin24k - lag;
            for (int i = 0; i < lim; ++i) {
                sum += wsig[i] * wsig[i + lag];
            }
            r[lag] = sum;
        }

        std::array<float, kLpcOrder> a{};
        std::array<float, kLpcOrder> a_tmp{};
        float err = r[0];

        for (int m = 1; m <= kLpcOrder; ++m) {
            float acc = r[m];
            for (int j = 1; j < m; ++j) {
                acc += a[j - 1] * r[m - j];
            }
            const float k = -acc / (err + 1e-12f);
            if (!std::isfinite(k) || std::fabs(k) >= 0.995f) {
                return false;
            }
            a_tmp[m - 1] = k;
            for (int j = 1; j < m; ++j) {
                a_tmp[j - 1] = a[j - 1] + k * a[m - 1 - j];
            }
            for (int j = 0; j < m; ++j) {
                a[j] = a_tmp[j];
            }
            err *= (1.0f - k * k);
            if (err <= 1e-12f) {
                return false;
            }
        }
        a_out = a;
        return true;
    }

    // ------------------------------------------------------------------------
    // Zero-Trig-Inside-Loop Chebyshev LPC <-> LSF (searches directly in x=cos(w))
    // ------------------------------------------------------------------------
    static inline double eval_cheby_clenshaw(const std::array<double, kLpcHalf + 1>& c, double x) noexcept {
        double b2 = 0.0;
        double b1 = c[0];
        const double two_x = 2.0 * x;
        for (int k = 1; k < kLpcHalf; ++k) {
            const double b0 = two_x * b1 - b2 + c[k];
            b2 = b1;
            b1 = b0;
        }
        return x * b1 - b2 + 0.5 * c[kLpcHalf];
    }

    static bool lpc_to_lsf_impl(const std::array<float, kLpcOrder>& a,
                                const std::array<double, kLsfGrid + 1>& cos_grid,
                                std::array<float, kLpcOrder>& lsf_out) noexcept {
        std::array<double, kLpcHalf + 1> p{};
        std::array<double, kLpcHalf + 1> q{};
        p[0] = 1.0;
        q[0] = 1.0;
        for (int k = 1; k <= kLpcHalf; ++k) {
            const double ak = static_cast<double>(a[k - 1]);
            const double am = static_cast<double>(a[kLpcOrder - k]);
            p[k] = (ak + am) - p[k - 1];
            q[k] = (ak - am) + q[k - 1];
        }

        // Roots strictly interlace in x = cos(w) descending from +1.0 down to -1.0!
        int found = 0;
        int grid_idx = 0;
        double cur_x = 1.0;

        for (int r = 0; r < kLpcOrder; ++r) {
            const auto& poly = ((r & 1) == 0) ? p : q;
            double x_hi = cur_x; // higher x == lower omega
            double f_hi = eval_cheby_clenshaw(poly, x_hi);

            while (grid_idx <= kLsfGrid && cos_grid[grid_idx] >= x_hi) {
                ++grid_idx;
            }

            bool bracketed = false;
            double x_lo = -1.0;
            double f_lo = 0.0;

            for (int g = grid_idx; g <= kLsfGrid; ++g) {
                const double xg = cos_grid[g];
                const double fg = eval_cheby_clenshaw(poly, xg);
                if (f_hi * fg <= 0.0) {
                    x_lo = xg;
                    f_lo = fg;
                    grid_idx = g;
                    bracketed = true;
                    break;
                }
                x_hi = xg;
                f_hi = fg;
            }

            if (!bracketed) {
                return false;
            }

            // Refine root directly in x-space (ZERO trig calls in refinement loop!)
            double lo = x_lo; // smaller x (larger omega)
            double hi = x_hi; // larger x (smaller omega)
            double fl = f_lo;
            double fh = f_hi;
            double best_x = 0.5 * (lo + hi);
            for (int it = 0; it < 12; ++it) {
                double mid = 0.5 * (lo + hi);
                if ((it & 1) == 1 && std::fabs(fh - fl) > 1e-14) {
                    const double sec = lo - fl * (hi - lo) / (fh - fl);
                    if (sec > lo + 0.05 * (hi - lo) && sec < hi - 0.05 * (hi - lo)) {
                        mid = sec;
                    }
                }
                const double fm = eval_cheby_clenshaw(poly, mid);
                best_x = mid;
                if (std::fabs(fm) < 1e-13 || (hi - lo) < 1e-8) {
                    break;
                }
                if (fl * fm <= 0.0) {
                    hi = mid;
                    fh = fm;
                } else {
                    lo = mid;
                    fl = fm;
                }
            }

            const double clamped_x = std::clamp(best_x, -0.9999999, 0.9999999);
            lsf_out[found++] = static_cast<float>(std::acos(clamped_x));
            cur_x = clamped_x - 1e-7;
        }

        return found == kLpcOrder;
    }

    static void lsf_to_lpc_d(const std::array<float, kLpcOrder>& lsf,
                             std::array<double, kLpcOrder>& a_out) noexcept {
        auto expand_poly = [](const std::array<float, kLpcOrder>& w, int parity,
                              std::array<double, kLpcHalf + 1>& f) noexcept {
            f.fill(0.0);
            f[0] = 1.0;
            for (int i = 0; i < kLpcHalf; ++i) {
                const double c = -2.0 * std::cos(static_cast<double>(w[2 * i + parity]));
                if (i == 0) {
                    f[1] = c;
                } else {
                    const double new_top = 2.0 * f[i - 1] + c * f[i];
                    for (int j = i; j >= 2; --j) {
                        f[j] = f[j] + c * f[j - 1] + f[j - 2];
                    }
                    f[1] = f[1] + c * f[0];
                    f[i + 1] = new_top;
                }
            }
        };

        std::array<double, kLpcHalf + 1> fp{};
        std::array<double, kLpcHalf + 1> fq{};
        expand_poly(lsf, 0, fp);
        expand_poly(lsf, 1, fq);

        for (int k = 1; k <= kLpcHalf; ++k) {
            const double pk = fp[k] + fp[k - 1];
            const double qk = fq[k] - fq[k - 1];
            a_out[k - 1] = 0.5 * (pk + qk);
            a_out[kLpcOrder - k] = 0.5 * (pk - qk);
        }
    }

    static void lsf_to_lpc_impl(const std::array<float, kLpcOrder>& lsf,
                                std::array<float, kLpcOrder>& a_out) noexcept {
        std::array<double, kLpcOrder> ad{};
        lsf_to_lpc_d(lsf, ad);
        for (int k = 0; k < kLpcOrder; ++k) {
            a_out[k] = static_cast<float>(ad[k]);
        }
    }

    // ------------------------------------------------------------------------
    // Strictly Monotonic Conformal All-Pass + Biometric Harmonic LSF Warp
    //   - Zero pole bunching anywhere on [0, pi] (bounded slope >= 0.70!)
    //   - Preserves proportional formant bandwidths (zero needle resonances!)
    //   - Shifts F1/F2/F3 non-linearly (resistant to resampling inversion!)
    // ------------------------------------------------------------------------
    void warp_lsf_diffeomorphism(const std::array<float, kLpcOrder>& lsf_in,
                                 float warp_amount,
                                 std::array<float, kLpcOrder>& lsf_out) const noexcept {
        // Convert VTL ratio beta -> exact 1st-order all-pass conformal parameter lambda
        //   Near DC/formant band: slope = (1 + lambda) / (1 - lambda) == beta
        //   => lambda = (beta - 1) / (beta + 1)
        const float beta = 1.0f + warp_amount * (std::clamp(smooth_vtl_scale_, 0.74f, 1.32f) - 1.0f);
        const float lambda = std::clamp((beta - 1.0f) / (beta + 1.0f), -0.17f, 0.17f);

        // Enforce strict diffeomorphism slope bound |2*k2| + |3*k3| <= 0.28
        float k2 = warp_amount * active_params_.nl_sin2;
        float k3 = warp_amount * active_params_.nl_sin3;
        const float deriv_budget = 2.0f * std::fabs(k2) + 3.0f * std::fabs(k3);
        if (deriv_budget > 0.28f) {
            const float s = 0.28f / deriv_budget;
            k2 *= s;
            k3 *= s;
        }

        for (int i = 0; i < kLpcOrder; ++i) {
            const float w = lsf_in[i];
            // Step 1: 1st-order all-pass conformal VTL warp (smooth across 0..12 kHz!)
            const float sw = std::sin(w);
            const float cw = std::cos(w);
            const float theta = w + 2.0f * std::atan2(lambda * sw, 1.0f - lambda * cw);
            // Step 2: 2nd + 3rd harmonic non-linear biometric vocal-tract signature warp
            const float w_nl = theta + k2 * std::sin(2.0f * theta) + k3 * std::sin(3.0f * theta);
            lsf_out[i] = std::clamp(w_nl, 0.022f, kPi - 0.022f);
        }

        // Preserve proportional minimum spacing so warped poles can NEVER become
        // sharper/higher-Q than ~1.22x the real speaker's own vocal tract!
        constexpr float kMinAbsGap = 0.020f;
        constexpr float kMinW = 0.022f;
        constexpr float kMaxW = kPi - 0.022f;

        lsf_out[0] = (std::max)(lsf_out[0], kMinW);
        for (int i = 1; i < kLpcOrder; ++i) {
            const float orig_gap = (std::max)(0.0f, lsf_in[i] - lsf_in[i - 1]);
            const float min_gap = (std::max)(kMinAbsGap, 0.80f * orig_gap);
            if (lsf_out[i] < lsf_out[i - 1] + min_gap) {
                lsf_out[i] = lsf_out[i - 1] + min_gap;
            }
        }
        if (lsf_out[kLpcOrder - 1] > kMaxW) {
            lsf_out[kLpcOrder - 1] = kMaxW;
            for (int i = kLpcOrder - 2; i >= 0; --i) {
                const float orig_gap = (std::max)(0.0f, lsf_in[i + 1] - lsf_in[i]);
                const float min_gap = (std::max)(kMinAbsGap, 0.80f * orig_gap);
                if (lsf_out[i] > lsf_out[i + 1] - min_gap) {
                    lsf_out[i] = lsf_out[i + 1] - min_gap;
                }
            }
        }
    }

    // ------------------------------------------------------------------------
    // GCI Pitch-Mark Tracking on Glottal Residual
    // ------------------------------------------------------------------------
    void push_mark(int64_t pos, float period) noexcept {
        marks_[mark_head_] = PitchMark{ pos, period };
        mark_head_ = (mark_head_ + 1) & 63;
        if (mark_count_ < 64) {
            ++mark_count_;
        }
    }

    void update_gci_marks() noexcept {
        const float t0 = std::clamp(smooth_t0_, 54.0f, 370.0f);
        const int64_t frontier = write_pos_ - 18;
        if (frontier < 64) {
            return;
        }
        if (mark_count_ == 0) {
            last_gci_pos_ = (std::max<int64_t>)(16, frontier - static_cast<int64_t>(t0));
            push_mark(last_gci_pos_, t0);
        }

        int safety = 0;
        while (last_gci_pos_ + static_cast<int64_t>(t0 * 1.24f) <= frontier && safety < 16) {
            ++safety;
            const float expected = static_cast<float>(last_gci_pos_) + t0;
            const int64_t lo = (std::max<int64_t>)(
                last_gci_pos_ + static_cast<int64_t>(t0 * 0.76f),
                write_pos_ - kRingSize + 32);
            const int64_t hi = (std::min<int64_t>)(
                last_gci_pos_ + static_cast<int64_t>(t0 * 1.24f),
                frontier);

            int64_t best_pos = static_cast<int64_t>(std::lrintf(expected));
            if (smooth_voicing_ > 0.28f && hi > lo) {
                float best_score = -1.0f;
                const float inv_span = 1.0f / (std::max)(1.0f, 0.26f * t0);
                for (int64_t n = lo; n <= hi; ++n) {
                    const float e_m = res_ring_[(n - 1) & kRingMask];
                    const float e_0 = res_ring_[n & kRingMask];
                    const float e_p = res_ring_[(n + 1) & kRingMask];
                    const float energy = e_0 * e_0 + 0.30f * (e_m * e_m + e_p * e_p);
                    const float dist = (static_cast<float>(n) - expected) * inv_span;
                    const float score = energy * (1.0f - 0.18f * dist * dist);
                    if (score > best_score) {
                        best_score = score;
                        best_pos = n;
                    }
                }
            }
            best_pos = std::clamp(best_pos, lo, hi);
            push_mark(best_pos, t0);
            last_gci_pos_ = best_pos;
        }
    }

    int64_t find_nearest_mark_pos(int64_t lo, int64_t hi) const noexcept {
        int64_t best = -1;
        int64_t best_d = 1000000;
        for (int i = 0; i < mark_count_; ++i) {
            const auto& m = marks_[i];
            if (m.pos >= lo && m.pos <= hi) {
                const int64_t d = std::llabs(m.pos - lo);
                if (d < best_d) {
                    best_d = d;
                    best = m.pos;
                }
            }
        }
        return best;
    }

    PitchMark pick_analysis_mark(int64_t target_pos) const noexcept {
        const float fallback_t0 = std::clamp(smooth_t0_, 54.0f, 370.0f);
        const int64_t oldest_valid = write_pos_ - kRingSize + kMaxHalfW + 8;
        PitchMark best{};
        best.pos = std::clamp(target_pos, oldest_valid, write_pos_ - kMaxHalfW - 4);
        best.period = fallback_t0;
        int64_t best_dist = 1000000000LL;

        for (int i = 0; i < mark_count_; ++i) {
            const auto& m = marks_[i];
            const int half_w = std::clamp(static_cast<int>(std::lrintf(0.95f * m.period)), 32, kMaxHalfW);
            if (m.pos - half_w < write_pos_ - kRingSize + 4) {
                continue;
            }
            if (m.pos + half_w >= write_pos_ - 1) {
                continue;
            }
            const int64_t dist = std::llabs(m.pos - target_pos);
            if (dist < best_dist) {
                best_dist = dist;
                best = m;
            }
        }
        return best;
    }

    static inline float median3(float a, float b, float c) noexcept {
        if (a > b) std::swap(a, b);
        if (b > c) std::swap(b, c);
        if (a > b) std::swap(a, b);
        return b;
    }

    // ---- Member storage (100% fixed-size inline arrays, zero heap allocs) ----
    PresetId preset_id_ = PresetId::Off;
    AnonymizerParams target_params_{};
    AnonymizerParams active_params_{};
    bool params_initialized_ = false;
    Telemetry telemetry_{};

    std::array<float, kHbPairs> hb_odd_{};
    std::array<float, kLpcWin24k> lpc_win_{};
    std::array<double, kLsfGrid + 1> lsf_cos_grid_{};
    std::array<float, kHannLutSize + 1> hann_lut_{};

    std::array<float, 32> hb_in_buf_{};
    int hb_in_pos_ = 0;
    std::array<float, 16> hb_out_buf_{};
    int hb_out_pos_ = 0;
    std::array<float, 1024> air_delay_buf_{};
    int air_delay_pos_ = 0;

    float hpf_b0_ = 1.0f, hpf_b1_ = 0.0f, hpf_b2_ = 0.0f, hpf_a1_ = 0.0f, hpf_a2_ = 0.0f;
    float hpf_x1_ = 0.0f, hpf_x2_ = 0.0f, hpf_y1_ = 0.0f, hpf_y2_ = 0.0f;
    float pre_x1_ = 0.0f;
    float de_y1_ = 0.0f;
    float dc_x1_ = 0.0f, dc_y1_ = 0.0f;

    std::array<float, kRingSize> vt_in_ring_{};
    std::array<float, kRingSize> pre_ring_{};
    std::array<float, kRingSize> res_ring_{};
    std::array<float, kRingSize> ola_ring_{};
    int64_t write_pos_ = 0;
    uint32_t subframe_counter_ = 0;

    std::array<float, kYinRingSize> yin_ring_{};
    int64_t yin_write_ = 0;
    float yin_decim_acc_ = 0.0f;
    int yin_decim_cnt_ = 0;
    float last_raw_f0_ = 0.0f;
    float last_raw_voicing_ = 0.0f;

    std::array<double, kLpcOrder> inv_state_{};
    std::array<double, kLpcOrder> ref_state_{};
    std::array<double, kLpcOrder> syn_state_{};
    std::array<float, kLpcOrder> uniform_lsf_{};
    std::array<float, kLpcOrder> prev_lsf_in_{};
    std::array<float, kLpcOrder> prev_lsf_warp_{};
    std::array<float, kLpcOrder> prev_lsf_ref_{};
    std::array<double, kLpcOrder> prev_lpc_in_{};
    std::array<double, kLpcOrder> prev_lpc_warp_{};
    std::array<double, kLpcOrder> prev_lpc_ref_{};
    std::array<double, kLpcOrder> cached_lpc_in_{};
    std::array<float, kLpcOrder> cached_lsf_in_{};
    std::array<float, kLpcOrder> cached_lsf_warp_{};
    std::array<float, kLpcOrder> cached_lsf_ref_{};
    std::array<SubframeSlot, kFifoSlots> subframe_fifo_{};
    int fifo_head_ = 0;

    std::array<PitchMark, 64> marks_{};
    int mark_count_ = 0;
    int mark_head_ = 0;
    int64_t last_gci_pos_ = 0;
    double next_synth_pos_ = 0.0;
    bool gci_initialized_ = false;
    bool was_voiced_ = false;
    std::array<float, 3> f0_hist_{};
    int f0_hist_idx_ = 0;
    float smooth_t0_ = 160.0f;
    float smooth_voicing_ = 0.0f;
    float voicing_sample_env_ = 0.0f;
    float speaker_f0_est_ = 150.0f;
    int speaker_f0_updates_ = 0;
    float smooth_pitch_ratio_ = 1.0f;
    float smooth_vtl_scale_ = 1.0f;

    float noise_floor_rms_ = 0.002f;
    float gate_env_ = 1.0f;
    float rms_gain_prev_ = 1.0f;
    float lim_env_ = 1.0f;

    std::array<float, kSubframe48k> in_acc_48k_{};
    int in_acc_len_ = 0;
    std::array<float, 256> out_q_48k_{};
    int out_q_rd_ = 0;
    int out_q_wr_ = 0;
    int out_q_cnt_ = 0;

    Biquad warmth_bq_{};
    Biquad presence_bq_{};
    Biquad comms_hp_bq_{};
    Biquad comms_lp_bq_{};
    Biquad comms_pk_bq_{};
};

} // namespace civ13::voice

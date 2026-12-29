// Portable offline tests for voice/voice_anonymizer.hpp and anonymizer
// routing rules in voice/voice_controls.hpp. Zero Windows, SDK or network deps.
#include "../voice/voice_anonymizer.hpp"
#include "../voice/voice_controls.hpp"

#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <new>
#include <vector>

namespace {
std::atomic<bool> g_track_allocs{false};
std::atomic<uint64_t> g_alloc_count{0};
} // namespace

void *operator new(std::size_t sz) {
  if (g_track_allocs.load(std::memory_order_relaxed)) {
    g_alloc_count.fetch_add(1, std::memory_order_relaxed);
  }
  if (void *p = std::malloc(sz == 0 ? 1 : sz)) return p;
  throw std::bad_alloc();
}
void operator delete(void *p) noexcept { std::free(p); }
void operator delete(void *p, std::size_t) noexcept { std::free(p); }

using namespace civ13::voice;

static int checks = 0;
static int failures = 0;
static void check(bool ok, const char *what) {
  ++checks;
  if (!ok) {
    ++failures;
    std::printf("FAIL: %s\n", what);
  }
}

static void test_bypass_and_latency() {
  VoiceAnonymizer off;
  off.set_preset(PresetId::Off);
  std::vector<int16_t> orig(960), buf(960);
  for (size_t i = 0; i < orig.size(); ++i)
    orig[i] = static_cast<int16_t>(std::sin(static_cast<double>(i) * 0.04) * 14000.0);
  buf = orig;
  off.process_mono_i16(buf.data(), buf.size());
  check(buf == orig, "Preset::Off is bit-exact bypass");

  VoiceAnonymizer id;
  AnonymizerParams p{};
  p.enabled = true;
  p.anchor_strength = 0.0f;
  p.pitch_semitones = 0.0f;
  p.vtl_scale = 1.0f;
  p.vtl_pitch_coupling = 0.0f;
  p.nl_sin2 = 0.0f;
  p.nl_sin3 = 0.0f;
  p.noise_gate_floor = 1.0f;
  id.set_params(p);

  std::vector<float> imp(4800, 0.0f);
  imp[1200] = 0.65f;
  for (size_t off_i = 0; off_i < imp.size(); off_i += 480)
    id.process_mono_f32(imp.data() + off_i, 480);
  int peak_idx = 0;
  float peak_val = 0.0f;
  for (size_t i = 0; i < imp.size(); ++i) {
    if (std::fabs(imp[i]) > peak_val) {
      peak_val = std::fabs(imp[i]);
      peak_idx = static_cast<int>(i);
    }
  }
  check(std::abs((peak_idx - 1200) - VoiceAnonymizer::algorithmic_latency_samples_48k()) <= 2 && peak_val > 0.45f,
        "exact 510-sample (10.625 ms) algorithmic latency");
}

static void test_all_presets_zero_alloc_and_stable() {
  VoiceAnonymizer eng;
  std::array<int16_t, 480> mono{};
  std::array<int16_t, 960> stereo{};

  g_alloc_count.store(0, std::memory_order_relaxed);
  g_track_allocs.store(true, std::memory_order_relaxed);
  for (int preset = 0; preset <= controls::max_anon_preset; ++preset) {
    eng.set_params(make_preset_by_id(preset, 4242));
    for (int f = 0; f < 10; ++f) {
      for (int i = 0; i < 480; ++i) {
        const double t = static_cast<double>(f * 480 + i) / 48000.0;
        const int16_t s = static_cast<int16_t>(
            (0.45 * std::sin(2.0 * 3.14159265 * 135.0 * t) +
             0.25 * std::sin(2.0 * 3.14159265 * 540.0 * t)) *
            22000.0);
        mono[i] = s;
        stereo[2 * i] = s;
        stereo[2 * i + 1] = s;
      }
      eng.process_mono_i16(mono.data(), mono.size());
      eng.process_interleaved_i16(stereo.data(), 480, 48000, 2);
    }
  }
  g_track_allocs.store(false, std::memory_order_relaxed);
  check(g_alloc_count.load(std::memory_order_relaxed) == 0, "zero heap allocations across all 12 presets");
  check(eng.telemetry().syn_reset_count == 0, "zero synthesis filter resets across all 12 presets");
}

static void test_scope_routing() {
  using controls::AnonScope;
  check(!controls::should_anonymize_rigmesh(AnonScope::off, 1, 'p'), "scope off never anonymizes rigmesh");
  check(!controls::should_anonymize_rigmesh(AnonScope::all, 0, 'p'), "preset 0 never anonymizes rigmesh");
  check(controls::should_anonymize_rigmesh(AnonScope::proximity, 1, 'p'), "proximity scope anonymizes 'p'");
  check(!controls::should_anonymize_rigmesh(AnonScope::proximity, 1, 't'), "proximity scope leaves team 't' natural");
  check(!controls::should_anonymize_rigmesh(AnonScope::proximity, 1, 'r'), "proximity scope leaves radio 'r' natural");
  check(controls::should_anonymize_rigmesh(AnonScope::all, 8, 't'), "all scope anonymizes team 't' with Civ13 preset");
  check(controls::should_anonymize_discord(AnonScope::proximity, 2, true), "proximity scope anonymizes Discord region call");
  check(!controls::should_anonymize_discord(AnonScope::proximity, 2, false), "proximity scope leaves Discord team call natural");
  check(controls::should_anonymize_discord(AnonScope::all, 2, false), "all scope anonymizes Discord team call");
}

int main() {
  test_bypass_and_latency();
  test_all_presets_zero_alloc_and_stable();
  test_scope_routing();
  std::printf("voice-anonymizer-tests: %d checks, %d failures\n", checks, failures);
  return failures == 0 ? 0 : 1;
}

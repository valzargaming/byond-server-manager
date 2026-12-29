#pragma once
// Optional real-time GPU Neural Voice Conversion sidecar client (NVCR/NVCA over
// 127.0.0.1 TCP) + HybridVoiceProcessor for civ13-voice.exe.
//
// Always-available path:
//   - Built-in header-only C++20 DSP engine (VoiceAnonymizer, 10.625 ms latency,
//     zero external dependencies, zero heap allocations in audio callbacks).
// Optional GPU neural path:
//   - Auto-discovers a local neural voice pack containing `neural_vc_worker.py`
//     (in `CIV13_VOICE_NEURAL_DIR`, `<exe_dir>\neural\`, or
//     `%LOCALAPPDATA%\Civ13\voice-neural\`).
//   - Spawns the worker on a background thread inside a Windows Job Object
//     (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE) ONLY when neural/auto mode is active
//     and anonymization is turned on.
//   - While warming up, or whenever no neural pack / CUDA GPU is present,
//     seamlessly runs the 10.625 ms C++20 DSP engine with zero dropouts.
//   - Never blocks Discord's synchronous UserAudioCapturedCallback audio thread.

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#include "voice_anonymizer.hpp"
#include "voice_controls.hpp"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <filesystem>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace civ13::voice {

namespace detail {

constexpr uint32_t kNvcrMagic = 0x5243564Eu; // 'NVCR'
constexpr uint32_t kNvcaMagic = 0x4143564Eu; // 'NVCA'

constexpr uint16_t kCmdAudio = 1;
constexpr uint16_t kCmdSetPreset = 2;
constexpr uint16_t kCmdSetSeed = 3;
constexpr uint16_t kCmdPing = 4;
constexpr uint16_t kCmdQuit = 5;

#pragma pack(push, 1)
struct NvcrHeader {
  uint32_t magic;
  uint16_t cmd;
  uint16_t preset_id;
  uint32_t seed_or_sr;
  uint32_t payload_bytes;
};
static_assert(sizeof(NvcrHeader) == 16, "NVCR header must be 16 bytes");

struct NvcaHeader {
  uint32_t magic;
  uint16_t status;
  uint16_t preset_id;
  float infer_ms;
  float algo_latency_ms;
  float rtf;
  float out_f0_hz;
  uint32_t underruns;
  uint32_t payload_bytes;
};
static_assert(sizeof(NvcaHeader) == 32, "NVCA header must be 32 bytes");
#pragma pack(pop)

inline bool send_exact_sock(SOCKET s, const void *data, size_t len) noexcept {
  const auto *ptr = static_cast<const char *>(data);
  size_t sent = 0;
  while (sent < len) {
    const int chunk = static_cast<int>((std::min<size_t>)(len - sent, 1 << 20));
    const int n = ::send(s, ptr + sent, chunk, 0);
    if (n <= 0) return false;
    sent += static_cast<size_t>(n);
  }
  return true;
}

inline bool recv_exact_sock(SOCKET s, void *data, size_t len) noexcept {
  auto *ptr = static_cast<char *>(data);
  size_t got = 0;
  while (got < len) {
    const int chunk = static_cast<int>((std::min<size_t>)(len - got, 1 << 20));
    const int n = ::recv(s, ptr + got, chunk, 0);
    if (n <= 0) return false;
    got += static_cast<size_t>(n);
  }
  return true;
}

inline std::filesystem::path exe_directory() {
  wchar_t buf[MAX_PATH]{};
  const DWORD n = GetModuleFileNameW(nullptr, buf, MAX_PATH);
  if (n == 0) return std::filesystem::current_path();
  return std::filesystem::path(buf).parent_path();
}

// Discovers an optional local neural voice worker without ever failing startup.
inline std::filesystem::path discover_neural_worker() {
  namespace fs = std::filesystem;
  std::vector<fs::path> roots;
  wchar_t env_buf[1024]{};
  if (GetEnvironmentVariableW(L"CIV13_VOICE_NEURAL_DIR", env_buf, 1024) > 0) {
    roots.emplace_back(env_buf);
  }
  roots.push_back(exe_directory() / L"neural");
  if (GetEnvironmentVariableW(L"LOCALAPPDATA", env_buf, 1024) > 0) {
    roots.push_back(fs::path(env_buf) / L"Civ13" / L"voice-neural");
  }
  std::error_code ec;
  for (const auto &r : roots) {
    const fs::path cand = r / L"neural_vc_worker.py";
    if (fs::is_regular_file(cand, ec)) return fs::weakly_canonical(cand, ec);
  }
  return {};
}

inline std::wstring build_worker_command(const std::filesystem::path &worker_py, int preset_id,
                                         uint32_t seed, int block_ms, int steps) {
  namespace fs = std::filesystem;
  std::error_code ec;
  const fs::path base = worker_py.parent_path();
  const fs::path venv_py = base / L".venv" / L"Scripts" / L"python.exe";
  std::wstring prefix = fs::is_regular_file(venv_py, ec)
                            ? (L"\"" + venv_py.wstring() + L"\"")
                            : L"py -3";
  return prefix + L" \"" + worker_py.wstring() + L"\" --port 0 --block-ms " +
         std::to_wstring(block_ms) + L" --steps " + std::to_wstring(steps) + L" --preset " +
         std::to_wstring(preset_id) + L" --seed " + std::to_wstring(seed);
}

// Spawns a suspended child process whose stdout is wired to a dedicated pipe
// while stdin and stderr are attached to NUL and handle inheritance is
// restricted via PROC_THREAD_ATTRIBUTE_HANDLE_LIST. Detaching stdin avoids a
// Windows kernel deadlock when civ13-voice.exe holds a blocking synchronous
// ReadFile on its redirected stdin pipe (Commands::start) while Python's
// init_sys_streams calls fstat(0); detaching stderr prevents un-drained parent
// stderr pipes from stalling verbose worker output.
inline bool spawn_detached_child(std::wstring cmd, const std::wstring &cwd,
                                 HANDLE &out_stdout_read, PROCESS_INFORMATION &out_pi) {
  out_stdout_read = nullptr;
  out_pi = {};

  SECURITY_ATTRIBUTES sa{};
  sa.nLength = sizeof(sa);
  sa.bInheritHandle = TRUE;
  HANDLE h_read = nullptr, h_write = nullptr;
  if (!CreatePipe(&h_read, &h_write, &sa, 0)) {
    return false;
  }
  SetHandleInformation(h_read, HANDLE_FLAG_INHERIT, 0);

  HANDLE h_nul_in = CreateFileW(
      L"NUL", GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
      &sa, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
  HANDLE h_nul_err = CreateFileW(
      L"NUL", GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
      &sa, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
  if (h_nul_in == INVALID_HANDLE_VALUE || h_nul_err == INVALID_HANDLE_VALUE) {
    if (h_nul_in != INVALID_HANDLE_VALUE) CloseHandle(h_nul_in);
    if (h_nul_err != INVALID_HANDLE_VALUE) CloseHandle(h_nul_err);
    CloseHandle(h_write);
    CloseHandle(h_read);
    return false;
  }

  STARTUPINFOEXW siex{};
  siex.StartupInfo.cb = sizeof(STARTUPINFOEXW);
  siex.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
  siex.StartupInfo.hStdInput = h_nul_in;
  siex.StartupInfo.hStdOutput = h_write;
  siex.StartupInfo.hStdError = h_nul_err;

  HANDLE inherit_list[3] = {h_nul_in, h_write, h_nul_err};
  SIZE_T attr_size = 0;
  InitializeProcThreadAttributeList(nullptr, 1, 0, &attr_size);
  std::vector<uint8_t> attr_buf(attr_size);
  bool have_attr_list = false;
  if (attr_size > 0) {
    auto *attr_list = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(attr_buf.data());
    if (InitializeProcThreadAttributeList(attr_list, 1, 0, &attr_size)) {
      if (UpdateProcThreadAttribute(
              attr_list, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
              inherit_list, sizeof(inherit_list), nullptr, nullptr)) {
        siex.lpAttributeList = attr_list;
        have_attr_list = true;
      } else {
        DeleteProcThreadAttributeList(attr_list);
      }
    }
  }

  DWORD creation_flags = CREATE_SUSPENDED | CREATE_NO_WINDOW;
  if (have_attr_list) {
    creation_flags |= EXTENDED_STARTUPINFO_PRESENT;
  } else {
    siex.StartupInfo.cb = sizeof(STARTUPINFOW);
  }

  std::vector<wchar_t> cmd_buf(cmd.begin(), cmd.end());
  cmd_buf.push_back(L'\0');

  const BOOL created = CreateProcessW(
      nullptr, cmd_buf.data(), nullptr, nullptr, TRUE,
      creation_flags, nullptr,
      cwd.empty() ? nullptr : cwd.c_str(), &siex.StartupInfo, &out_pi);

  if (have_attr_list) {
    DeleteProcThreadAttributeList(siex.lpAttributeList);
  }
  CloseHandle(h_nul_in);
  CloseHandle(h_nul_err);
  CloseHandle(h_write);

  if (!created) {
    CloseHandle(h_read);
    out_pi = {};
    return false;
  }

  out_stdout_read = h_read;
  return true;
}

} // namespace detail

// Manages an optional local neural_vc_worker.py subprocess over 127.0.0.1 TCP.
class NeuralSidecarClient {
public:
  // Default streaming neural geometry (updated to match RTX 3080 Ti Pareto sweep).
  static constexpr int kDefaultBlockMs = 100;
  static constexpr int kDefaultSteps = 6;
  static constexpr size_t kBlockSamples = static_cast<size_t>(kDefaultBlockMs) * 48; // 4800 @ 48 kHz

  NeuralSidecarClient() = default;
  ~NeuralSidecarClient() { stop(); }

  NeuralSidecarClient(const NeuralSidecarClient &) = delete;
  NeuralSidecarClient &operator=(const NeuralSidecarClient &) = delete;

  bool ready() const noexcept { return ready_.load(std::memory_order_acquire); }
  bool starting() const noexcept { return starting_.load(std::memory_order_acquire); }
  bool available_on_disk() const { return !detail::discover_neural_worker().empty(); }
  int latency_tenths_ms() const noexcept { return latency_tenths_ms_.load(std::memory_order_relaxed); }

  // Starts the sidecar asynchronously on a background thread if discovered on disk.
  void ensure_started(int preset_id, uint32_t seed, int block_ms = kDefaultBlockMs, int steps = kDefaultSteps) {
    if (ready() || starting() || failed_.load(std::memory_order_acquire)) return;
    const auto worker_py = detail::discover_neural_worker();
    if (worker_py.empty()) {
      failed_.store(true, std::memory_order_release);
      return;
    }
    stop_flag_.store(false, std::memory_order_release);
    starting_.store(true, std::memory_order_release);
    block_samples_.store(static_cast<size_t>(block_ms) * 48, std::memory_order_release);
    worker_thread_ = std::thread([this, worker_py, preset_id, seed, block_ms, steps] {
      run_loop(worker_py, preset_id, seed, block_ms, steps);
    });
  }

  void set_target(int preset_id, uint32_t seed) {
    std::lock_guard<std::mutex> lock(queue_mu_);
    desired_preset_ = preset_id;
    desired_seed_ = seed;
    preset_dirty_ = true;
    queue_cv_.notify_one();
  }

  // Non-blocking submit/poll for real-time audio loops.
  // Pushes mono S16LE capture frames into the async neural queue and pops an equal
  // number of anonymized samples when available. Returns false while priming or
  // when the neural sidecar is unavailable (caller should use C++20 DSP fallback).
  bool try_process_nonblocking(const int16_t *in_pcm, int16_t *out_pcm, size_t count) {
    if (!ready() || !in_pcm || !out_pcm || count == 0) return false;
    const size_t block_n = block_samples_.load(std::memory_order_acquire);
    {
      std::lock_guard<std::mutex> lock(queue_mu_);
      const size_t old = in_fifo_.size();
      in_fifo_.resize(old + count);
      for (size_t i = 0; i < count; ++i) {
        in_fifo_[old + i] = static_cast<float>(in_pcm[i]) * (1.0f / 32768.0f);
      }
      // Keep backlog tightly bounded (<= 2 chunks) to prevent latency creep
      if (in_fifo_.size() > block_n * 3) {
        in_fifo_.erase(in_fifo_.begin(), in_fifo_.begin() + static_cast<std::ptrdiff_t>(in_fifo_.size() - block_n * 2));
      }
      if (in_fifo_.size() >= block_n) queue_cv_.notify_one();

      if (out_fifo_.size() < count) return false;
      for (size_t i = 0; i < count; ++i) {
        const float v = std::clamp(out_fifo_.front(), -1.0f, 1.0f);
        out_fifo_.pop_front();
        const int iv = static_cast<int>(std::lrintf(v * 32767.0f));
        out_pcm[i] = static_cast<int16_t>(std::clamp(iv, -32768, 32767));
      }
      return true;
    }
  }

  void clear_buffers() {
    std::lock_guard<std::mutex> lock(queue_mu_);
    in_fifo_.clear();
    out_fifo_.clear();
  }

  void stop() {
    stop_flag_.store(true, std::memory_order_release);
    ready_.store(false, std::memory_order_release);
    queue_cv_.notify_all();
    if (worker_thread_.joinable()) worker_thread_.join();
    starting_.store(false, std::memory_order_release);
    failed_.store(false, std::memory_order_release);
  }

private:
  void run_loop(const std::filesystem::path &worker_py, int init_preset, uint32_t init_seed,
                int block_ms, int steps) {
    HANDLE h_job = CreateJobObjectW(nullptr, nullptr);
    if (!h_job) {
      starting_.store(false, std::memory_order_release);
      failed_.store(true, std::memory_order_release);
      return;
    }
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION jeli{};
    jeli.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    if (!SetInformationJobObject(h_job, JobObjectExtendedLimitInformation, &jeli, sizeof(jeli))) {
      CloseHandle(h_job);
      starting_.store(false, std::memory_order_release);
      failed_.store(true, std::memory_order_release);
      return;
    }

    HANDLE h_read = nullptr;
    PROCESS_INFORMATION pi{};
    const std::wstring cmd = detail::build_worker_command(worker_py, init_preset, init_seed, block_ms, steps);
    const std::wstring cwd = worker_py.parent_path().wstring();
    if (!detail::spawn_detached_child(cmd, cwd, h_read, pi)) {
      CloseHandle(h_job);
      starting_.store(false, std::memory_order_release);
      failed_.store(true, std::memory_order_release);
      return;
    }

    if (!AssignProcessToJobObject(h_job, pi.hProcess)) {
      TerminateProcess(pi.hProcess, 1);
      CloseHandle(pi.hThread);
      CloseHandle(pi.hProcess);
      CloseHandle(h_read);
      CloseHandle(h_job);
      starting_.store(false, std::memory_order_release);
      failed_.store(true, std::memory_order_release);
      return;
    }
    ResumeThread(pi.hThread);
    CloseHandle(pi.hThread);

    // Wait for "READY <port>" line from worker stdout
    uint16_t port = 0;
    std::string line;
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(120);
    while (!stop_flag_.load(std::memory_order_acquire) && std::chrono::steady_clock::now() < deadline) {
      DWORD avail = 0;
      if (!PeekNamedPipe(h_read, nullptr, 0, nullptr, &avail, nullptr)) break;
      if (avail == 0) {
        if (WaitForSingleObject(pi.hProcess, 50) == WAIT_OBJECT_0) break;
        continue;
      }
      char ch = 0;
      DWORD got = 0;
      if (!ReadFile(h_read, &ch, 1, &got, nullptr) || got == 0) break;
      if (ch == '\r') continue;
      if (ch == '\n') {
        if (line.rfind("READY ", 0) == 0) {
          const int p = std::atoi(line.c_str() + 6);
          if (p > 0 && p <= 65535) {
            port = static_cast<uint16_t>(p);
            break;
          }
        }
        line.clear();
      } else {
        line.push_back(ch);
      }
    }

    SOCKET sock = INVALID_SOCKET;
    if (port != 0 && !stop_flag_.load(std::memory_order_acquire)) {
      sock = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
      if (sock != INVALID_SOCKET) {
        int nodelay = 1;
        setsockopt(sock, IPPROTO_TCP, TCP_NODELAY, reinterpret_cast<const char *>(&nodelay), sizeof(nodelay));
        DWORD timeout_ms = 5000;
        setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char *>(&timeout_ms), sizeof(timeout_ms));
        setsockopt(sock, SOL_SOCKET, SO_SNDTIMEO, reinterpret_cast<const char *>(&timeout_ms), sizeof(timeout_ms));
        sockaddr_in addr{};
        addr.sin_family = AF_INET;
        addr.sin_port = htons(port);
        inet_pton(AF_INET, "127.0.0.1", &addr.sin_addr);
        if (::connect(sock, reinterpret_cast<sockaddr *>(&addr), sizeof(addr)) != 0) {
          closesocket(sock);
          sock = INVALID_SOCKET;
        }
      }
    }

    if (sock == INVALID_SOCKET) {
      CloseHandle(h_read);
      CloseHandle(pi.hProcess);
      CloseHandle(h_job);
      starting_.store(false, std::memory_order_release);
      failed_.store(true, std::memory_order_release);
      return;
    }

    // Verify PING and read initial algorithmic latency
    detail::NvcaHeader ping_ans{};
    if (!exchange_sock(sock, detail::kCmdPing, 0, 0, nullptr, 0, nullptr, ping_ans)) {
      closesocket(sock);
      CloseHandle(h_read);
      CloseHandle(pi.hProcess);
      CloseHandle(h_job);
      starting_.store(false, std::memory_order_release);
      failed_.store(true, std::memory_order_release);
      return;
    }

    latency_tenths_ms_.store(static_cast<int>(std::lrintf(ping_ans.algo_latency_ms * 10.0f)),
                             std::memory_order_relaxed);
    starting_.store(false, std::memory_order_release);
    ready_.store(true, std::memory_order_release);

    const size_t block_n = block_samples_.load(std::memory_order_acquire);
    std::vector<float> chunk_in(block_n);
    std::vector<float> chunk_out;

    while (!stop_flag_.load(std::memory_order_acquire)) {
      bool do_preset = false;
      bool do_audio = false;
      int next_preset = 0;
      uint32_t next_seed = 4242;

      {
        std::unique_lock<std::mutex> lock(queue_mu_);
        queue_cv_.wait_for(lock, std::chrono::milliseconds(50), [&] {
          return stop_flag_.load(std::memory_order_acquire) || preset_dirty_ || in_fifo_.size() >= block_n;
        });
        if (stop_flag_.load(std::memory_order_acquire)) break;
        if (preset_dirty_) {
          do_preset = true;
          next_preset = desired_preset_;
          next_seed = desired_seed_;
          preset_dirty_ = false;
        } else if (in_fifo_.size() >= block_n) {
          do_audio = true;
          std::memcpy(chunk_in.data(), in_fifo_.data(), block_n * sizeof(float));
          in_fifo_.erase(in_fifo_.begin(), in_fifo_.begin() + static_cast<std::ptrdiff_t>(block_n));
          next_preset = desired_preset_;
          next_seed = desired_seed_;
        }
      }

      if (do_preset) {
        detail::NvcaHeader ans{};
        if (!exchange_sock(sock, detail::kCmdSetPreset, static_cast<uint16_t>(next_preset), next_seed,
                           nullptr, 0, nullptr, ans)) {
          break;
        }
        latency_tenths_ms_.store(static_cast<int>(std::lrintf(ans.algo_latency_ms * 10.0f)),
                                 std::memory_order_relaxed);
      } else if (do_audio) {
        detail::NvcaHeader ans{};
        if (!exchange_sock(sock, detail::kCmdAudio, static_cast<uint16_t>(next_preset), next_seed,
                           chunk_in.data(), chunk_in.size(), &chunk_out, ans)) {
          break;
        }
        const float total_ms = ans.algo_latency_ms + ans.infer_ms;
        latency_tenths_ms_.store(static_cast<int>(std::lrintf(total_ms * 10.0f)),
                                 std::memory_order_relaxed);
        std::lock_guard<std::mutex> lock(queue_mu_);
        for (float s : chunk_out) out_fifo_.push_back(s);
        while (out_fifo_.size() > block_n * 3) out_fifo_.pop_front();
      }
    }

    ready_.store(false, std::memory_order_release);
    detail::NvcaHeader quit_ans{};
    exchange_sock(sock, detail::kCmdQuit, 0, 0, nullptr, 0, nullptr, quit_ans);
    closesocket(sock);
    WaitForSingleObject(pi.hProcess, 1500);
    CloseHandle(h_read);
    CloseHandle(pi.hProcess);
    CloseHandle(h_job); // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE guarantees child cleanup
  }

  static bool exchange_sock(SOCKET sock, uint16_t cmd, uint16_t preset_id, uint32_t seed_or_sr,
                            const float *in_pcm, size_t n_samples, std::vector<float> *out_pcm,
                            detail::NvcaHeader &hdr_out) noexcept {
    detail::NvcrHeader req{};
    req.magic = detail::kNvcrMagic;
    req.cmd = cmd;
    req.preset_id = preset_id;
    req.seed_or_sr = seed_or_sr;
    req.payload_bytes = static_cast<uint32_t>(n_samples * sizeof(float));
    if (!detail::send_exact_sock(sock, &req, sizeof(req))) return false;
    if (req.payload_bytes > 0 && in_pcm) {
      if (!detail::send_exact_sock(sock, in_pcm, req.payload_bytes)) return false;
    }
    if (!detail::recv_exact_sock(sock, &hdr_out, sizeof(hdr_out))) return false;
    if (hdr_out.magic != detail::kNvcaMagic || hdr_out.status != 0) return false;
    if (hdr_out.payload_bytes > 0) {
      if (hdr_out.payload_bytes > 16u * 1024u * 1024u) return false;
      const size_t n_out = hdr_out.payload_bytes / sizeof(float);
      if (out_pcm) {
        out_pcm->resize(n_out);
        if (!detail::recv_exact_sock(sock, out_pcm->data(), hdr_out.payload_bytes)) return false;
      } else {
        std::vector<char> sink(hdr_out.payload_bytes);
        if (!detail::recv_exact_sock(sock, sink.data(), hdr_out.payload_bytes)) return false;
      }
    } else if (out_pcm) {
      out_pcm->clear();
    }
    return true;
  }

  std::atomic<bool> ready_{false};
  std::atomic<bool> starting_{false};
  std::atomic<bool> failed_{false};
  std::atomic<bool> stop_flag_{false};
  std::atomic<int> latency_tenths_ms_{1680};
  std::atomic<size_t> block_samples_{kBlockSamples};

  std::mutex queue_mu_;
  std::condition_variable queue_cv_;
  int desired_preset_ = 1;
  uint32_t desired_seed_ = 4242;
  bool preset_dirty_ = false;
  std::vector<float> in_fifo_;
  std::deque<float> out_fifo_;
  std::thread worker_thread_;
};

// Thread-safe hybrid anonymizer shared across Rigmesh WASAPI capture and Discord
// Social SDK UserAudioCapturedCallback in civ13-voice.exe.
class HybridVoiceProcessor {
public:
  HybridVoiceProcessor() = default;
  ~HybridVoiceProcessor() { neural_.stop(); }

  void apply_config(const controls::AnonConfig &cfg) {
    bool start_neural = false;
    bool stop_neural = false;
    {
      std::lock_guard<std::mutex> lock(mu_);
      const bool preset_changed = (cfg.preset != cfg_.preset || cfg.seed != cfg_.seed);
      cfg_ = cfg;
      dsp_rigmesh_.set_params(make_preset_by_id(cfg.preset, cfg.seed));
      dsp_discord_.set_params(make_preset_by_id(cfg.preset, cfg.seed));
      if (preset_changed) {
        neural_.set_target(cfg.preset, cfg.seed);
      }
      const bool active = (cfg.preset > 0) && (cfg.scope != controls::AnonScope::off || cfg.preview);
      const bool wants_neural = active && (cfg.engine == controls::AnonEngine::auto_mode ||
                                           cfg.engine == controls::AnonEngine::neural);
      start_neural = wants_neural;
      stop_neural = !wants_neural && cfg.engine == controls::AnonEngine::dsp;
    }
    if (stop_neural) neural_.stop();
    else if (start_neural) neural_.ensure_started(cfg.preset, cfg.seed);
  }

  controls::AnonConfig config() const {
    std::lock_guard<std::mutex> lock(mu_);
    return cfg_;
  }

  // Processes mono 48 kHz S16LE Rigmesh / preview PCM in place.
  void process_rigmesh_inplace(std::vector<int16_t> &samples, char channel, bool is_preview) {
    if (samples.empty()) return;
    controls::AnonConfig cfg;
    {
      std::lock_guard<std::mutex> lock(mu_);
      cfg = cfg_;
    }
    const bool active = is_preview ? (cfg.preset > 0)
                                   : controls::should_anonymize_rigmesh(cfg.scope, cfg.preset, channel);
    if (!active) return;

    const bool use_neural = (cfg.engine != controls::AnonEngine::dsp) && neural_.ready();
    if (use_neural) {
      std::vector<int16_t> out(samples.size());
      if (neural_.try_process_nonblocking(samples.data(), out.data(), samples.size())) {
        samples.swap(out);
        return;
      }
    }
    // Ultra-low-latency 10.625 ms C++20 DSP (always available / seamless warmup fallback)
    std::lock_guard<std::mutex> lock(mu_);
    dsp_rigmesh_.process_mono_i16(samples.data(), samples.size());
  }

  // Real-time in-place callback for Discord_Client_UserAudioCapturedCallback.
  // Strictly non-blocking: uses neural queue only when already primed, else C++20 DSP.
  void process_discord_inplace(int16_t *data, uint64_t samples_per_channel, int32_t sample_rate,
                               uint64_t channels, bool is_region_call) noexcept {
    if (!data || samples_per_channel == 0 || channels == 0) return;
    std::lock_guard<std::mutex> lock(mu_);
    if (!controls::should_anonymize_discord(cfg_.scope, cfg_.preset, is_region_call)) return;
    if (sample_rate == VoiceAnonymizer::kSampleRate48k && channels == 1 &&
        cfg_.engine != controls::AnonEngine::dsp && neural_.ready()) {
      std::array<int16_t, 960> out{};
      if (samples_per_channel <= out.size() &&
          neural_.try_process_nonblocking(data, out.data(), static_cast<size_t>(samples_per_channel))) {
        std::memcpy(data, out.data(), static_cast<size_t>(samples_per_channel) * sizeof(int16_t));
        return;
      }
    }
    dsp_discord_.process_interleaved_i16(data, static_cast<size_t>(samples_per_channel),
                                         static_cast<int>(sample_rate), static_cast<int>(channels));
  }

  std::string status_event() const {
    std::lock_guard<std::mutex> lock(mu_);
    const bool active = (cfg_.preset > 0) && (cfg_.scope != controls::AnonScope::off || cfg_.preview);
    const bool gpu_ready = neural_.ready();
    const char *active_eng = "off";
    int latency_tenths = 0;
    if (active) {
      if (cfg_.engine != controls::AnonEngine::dsp && gpu_ready) {
        active_eng = "neural";
        latency_tenths = neural_.latency_tenths_ms();
      } else {
        active_eng = "dsp";
        latency_tenths = static_cast<int>(std::lrintf(VoiceAnonymizer::algorithmic_latency_ms() * 10.0f));
      }
    }
    return controls::anon_status_event(active_eng, cfg_.preset, cfg_.scope, cfg_.preview,
                                       latency_tenths, gpu_ready);
  }

private:
  mutable std::mutex mu_;
  controls::AnonConfig cfg_;
  VoiceAnonymizer dsp_rigmesh_;
  VoiceAnonymizer dsp_discord_;
  NeuralSidecarClient neural_;
};

} // namespace civ13::voice

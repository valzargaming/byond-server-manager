// Windows regression test for NeuralSidecarClient process spawning:
// verifies that detail::spawn_detached_child detaches child stdin/stderr to NUL
// and restricts inherited handles so a child calling _fstat(0) (like Python's
// init_sys_streams) never deadlocks when the parent holds an active blocking
// synchronous ReadFile on its redirected stdin pipe (Commands::start).
#include "../voice/neural_vc_client.hpp"

#include <sys/stat.h>
#include <io.h>

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <string>
#include <thread>

namespace {

int checks = 0;
int failures = 0;

void check(bool ok, const char *what) {
  ++checks;
  if (!ok) {
    ++failures;
    std::printf("FAIL: %s\n", what);
  }
}

int run_child_probe() {
  const HANDLE h_in = GetStdHandle(STD_INPUT_HANDLE);
  const HANDLE h_err = GetStdHandle(STD_ERROR_HANDLE);
  if (h_in == nullptr || h_in == INVALID_HANDLE_VALUE) return 10;
  if (h_err == nullptr || h_err == INVALID_HANDLE_VALUE) return 11;

  // Must be detached to NUL (FILE_TYPE_CHAR), never an inherited pipe.
  if (GetFileType(h_in) != FILE_TYPE_CHAR) return 12;
  if (GetFileType(h_err) != FILE_TYPE_CHAR) return 13;

  // Exact CRT call Python 3.11's init_sys_streams makes on fd 0 that deadlocks
  // in the Windows kernel if fd 0 points to a parent's synchronous stdin pipe
  // with an active ReadFile pending.
  struct _stat st{};
  if (_fstat(0, &st) != 0) return 14;

  // Verify large stderr writes do not block (redirected to NUL, not a 4 KB pipe).
  std::string noise(16384, 'w');
  std::fwrite(noise.data(), 1, noise.size(), stderr);
  std::fflush(stderr);

  std::printf("READY 12345\n");
  std::fflush(stdout);
  return 0;
}

void test_open_stdin_pipe_no_deadlock() {
  SECURITY_ATTRIBUTES sa{};
  sa.nLength = sizeof(sa);
  sa.bInheritHandle = TRUE;

  HANDLE stdin_r = nullptr, stdin_w = nullptr;
  check(CreatePipe(&stdin_r, &stdin_w, &sa, 0) != FALSE, "create simulated parent stdin pipe");

  HANDLE stderr_r = nullptr, stderr_w = nullptr;
  check(CreatePipe(&stderr_r, &stderr_w, &sa, 0) != FALSE, "create simulated un-drained parent stderr pipe");

  const HANDLE orig_in = GetStdHandle(STD_INPUT_HANDLE);
  const HANDLE orig_err = GetStdHandle(STD_ERROR_HANDLE);
  check(SetStdHandle(STD_INPUT_HANDLE, stdin_r) != FALSE, "install simulated stdin pipe");
  check(SetStdHandle(STD_ERROR_HANDLE, stderr_w) != FALSE, "install simulated stderr pipe");

  // Hold an active synchronous ReadFile on stdin_r (matching Commands::start).
  std::atomic<bool> reader_started{false};
  std::atomic<bool> reader_done{false};
  std::thread reader([&] {
    reader_started.store(true, std::memory_order_release);
    char ch = 0;
    DWORD got = 0;
    ReadFile(stdin_r, &ch, 1, &got, nullptr);
    reader_done.store(true, std::memory_order_release);
  });

  // Give the reader thread time to enter ReadFile in the kernel.
  while (!reader_started.load(std::memory_order_acquire)) {
    std::this_thread::sleep_for(std::chrono::milliseconds(1));
  }
  std::this_thread::sleep_for(std::chrono::milliseconds(40));

  wchar_t self_path[MAX_PATH]{};
  const DWORD n = GetModuleFileNameW(nullptr, self_path, MAX_PATH);
  check(n > 0 && n < MAX_PATH, "resolve test executable path");

  std::wstring cmd = std::wstring(L"\"") + self_path + L"\" --child-probe";
  HANDLE child_stdout = nullptr;
  PROCESS_INFORMATION pi{};
  const bool spawned = civ13::voice::detail::spawn_detached_child(cmd, L"", child_stdout, pi);
  check(spawned, "spawn_detached_child succeeded while parent stdin ReadFile is blocked");

  std::string line;
  DWORD exit_code = 999;
  if (spawned) {
    ResumeThread(pi.hThread);
    CloseHandle(pi.hThread);

    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
    while (std::chrono::steady_clock::now() < deadline) {
      DWORD avail = 0;
      if (!PeekNamedPipe(child_stdout, nullptr, 0, nullptr, &avail, nullptr)) break;
      if (avail == 0) {
        if (WaitForSingleObject(pi.hProcess, 25) == WAIT_OBJECT_0) {
          if (!PeekNamedPipe(child_stdout, nullptr, 0, nullptr, &avail, nullptr) || avail == 0) break;
        }
        continue;
      }
      char ch = 0;
      DWORD got = 0;
      if (!ReadFile(child_stdout, &ch, 1, &got, nullptr) || got == 0) break;
      if (ch == '\r') continue;
      if (ch == '\n') break;
      line.push_back(ch);
    }

    const DWORD wait_rc = WaitForSingleObject(pi.hProcess, 5000);
    if (wait_rc == WAIT_OBJECT_0) {
      GetExitCodeProcess(pi.hProcess, &exit_code);
    } else {
      TerminateProcess(pi.hProcess, 99);
    }
    CloseHandle(child_stdout);
    CloseHandle(pi.hProcess);
  }

  // The parent stdin reader must STILL be blocked (child did not disturb or inherit it).
  check(!reader_done.load(std::memory_order_acquire), "parent stdin reader remained blocked until unblocked by parent");
  check(line == "READY 12345", "child probe emitted READY 12345 without deadlocking on parent stdin pipe");
  check(exit_code == 0, "child probe verified FILE_TYPE_CHAR NUL stdin/stderr and _fstat(0) == 0");

  // Unblock and join the parent stdin reader cleanly, then restore standard handles.
  const char wake = '\n';
  DWORD written = 0;
  WriteFile(stdin_w, &wake, 1, &written, nullptr);
  reader.join();
  check(reader_done.load(std::memory_order_acquire), "parent stdin reader unblocked cleanly");

  // Confirm nothing leaked into the parent's un-drained stderr pipe either.
  DWORD stderr_avail = 0;
  PeekNamedPipe(stderr_r, nullptr, 0, nullptr, &stderr_avail, nullptr);
  check(stderr_avail == 0, "child stderr wrote to NUL rather than parent stderr pipe");

  SetStdHandle(STD_INPUT_HANDLE, orig_in);
  SetStdHandle(STD_ERROR_HANDLE, orig_err);
  CloseHandle(stdin_r);
  CloseHandle(stdin_w);
  CloseHandle(stderr_r);
  CloseHandle(stderr_w);
}

} // namespace

int main(int argc, char **argv) {
  if (argc >= 2 && std::strcmp(argv[1], "--child-probe") == 0) {
    return run_child_probe();
  }
  test_open_stdin_pipe_no_deadlock();
  std::printf("neural-sidecar-tests: %d checks, %d failures\n", checks, failures);
  return failures == 0 ? 0 : 1;
}

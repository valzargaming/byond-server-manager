#pragma once
// Launcher voice controls through the voice app (civ13-voice.exe --chat 2).
// Portable rules only: no SDK or Windows types, so
// tests/voice_controls_tests.cpp checks all of it offline with a fake client.
//
// The launcher passes --chat 2 only when voice\civ13-voice.json declares
// "team_chat": 2 or more. Version 2 keeps every version 1 team chat line
// (team_chat.hpp, with the prefix "C13V 2 ") and adds:
//   voice app -> launcher (stdout):
//     C13V 2 voice <state>            waiting | connecting | connected | disconnected | left
//     C13V 2 settings <mute 0|1> <deafen 0|1> <volume 0-200>
//     C13V 2 speaking <id> <r|t> <0|1> <name>
//                                     id: 0 is you, 1 and up are other players
//                                     for this run only (never a Discord ID);
//                                     r region voice, t team radio
//     C13V 2 transport <mode>         discord | rigmesh | hybrid
//     C13V 2 anon <engine> <preset> <scope> <preview> <latency_tenths_ms> <gpu_ready>
//                                     active engine: off | dsp | neural
//     C13V 2 error <code> <text>      token_unreachable | token_refused | signin | discord
//   launcher -> voice app (stdin, beside "send"):
//     mute 0|1                        my microphone in every call
//     deafen 0|1                      all incoming audio (and my microphone)
//     volume <0-200>                  overall incoming volume, percent
//     anon_preset <0-11>              0 off, 1-6 Raider/Comms, 7 seeded, 8-11 Civ13 roles
//     anon_scope <off|proximity|all>  ARC Raiders-style channel scope
//     anon_engine <auto|neural|dsp>   preferred anonymizer engine
//     anon_seed <uint32>              deterministic seed for preset 7
//     anon_preview <0|1>              local headphone loopback monitor
//     leave                           leave both calls and exit; the game keeps running
//     retry                           ask the voice service for a token now
// Text fields are base64 of UTF-8 as in team_chat.hpp. Speaking lines are
// only sent for players this player can hear: region players in sight and
// team radio while the game lets the player hear it.
#include "team_chat.hpp"

#include <algorithm>
#include <cstdint>
#include <map>
#include <optional>
#include <set>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

namespace civ13::voice::controls {

constexpr int version = 2;
constexpr int max_volume = 200;
constexpr int default_volume = 100;
// Token fetch failures in a row before the launcher is told.
constexpr int token_failures_reported = 3;

inline std::string prefix() { return "C13V " + std::to_string(version) + " "; }

// civ13-voice.exe exit codes. The launcher (VoiceControl.cs) turns them into
// a message and a Retry; keep both lists in step.
enum class AppExit : int {
  closed = 0,      // the game closed, Leave voice, or Ctrl+C
  arguments = 2,   // bad command line or no voice key on stdin
  token_failed = 4,
  game_gone = 7,   // the game stopped knowing this voice key
  sdk_missing = 8, // discord_partner_sdk.dll missing or incomplete beside the app
};

enum class Kind {
  mute,
  deafen,
  volume,
  leave,
  retry,
  anon_preset,
  anon_scope,
  anon_engine,
  anon_seed,
  anon_preview,
};

enum class AnonEngine : int { auto_mode = 0, neural = 1, dsp = 2 };
enum class AnonScope : int { off = 0, proximity = 1, all = 2 };
constexpr int max_anon_preset = 11;

inline const char *anon_engine_word(AnonEngine e) {
  switch (e) {
  case AnonEngine::auto_mode: return "auto";
  case AnonEngine::neural: return "neural";
  case AnonEngine::dsp: return "dsp";
  }
  return "auto";
}

inline const char *anon_scope_word(AnonScope s) {
  switch (s) {
  case AnonScope::off: return "off";
  case AnonScope::proximity: return "proximity";
  case AnonScope::all: return "all";
  }
  return "off";
}

struct AnonConfig {
  AnonEngine engine = AnonEngine::auto_mode;
  AnonScope scope = AnonScope::off;
  int preset = 0; // 0 = off, 1..11 = persona / seeded
  uint32_t seed = 4242;
  bool preview = false;
};

// ARC Raiders-style scope gating for Rigmesh channels ('p' proximity, 'r' radio, 't' team).
constexpr bool should_anonymize_rigmesh(AnonScope scope, int preset, char channel) {
  if (scope == AnonScope::off || preset <= 0 || preset > max_anon_preset) return false;
  if (scope == AnonScope::all) return true;
  return channel == 'p';
}

// ARC Raiders-style scope gating for Discord Social SDK calls (region vs team call).
constexpr bool should_anonymize_discord(AnonScope scope, int preset, bool is_region_call) {
  if (scope == AnonScope::off || preset <= 0 || preset > max_anon_preset) return false;
  if (scope == AnonScope::all) return true;
  return is_region_call;
}

struct Command {
  Kind kind = Kind::leave;
  int value = 0;
  uint32_t u32 = 0;
};

// One stdin line. "send" and anything unknown give null.
inline std::optional<Command> parse_command(std::string_view line) {
  while (!line.empty() && (line.back() == '\r' || line.back() == '\n')) line.remove_suffix(1);
  if (line == "leave") return Command{Kind::leave, 0, 0};
  if (line == "retry") return Command{Kind::retry, 0, 0};
  const auto flag = [](std::string_view v) -> std::optional<int> {
    if (v == "0") return 0;
    if (v == "1") return 1;
    return std::nullopt;
  };
  const auto uint_range = [](std::string_view digits, uint64_t limit) -> std::optional<uint32_t> {
    if (digits.empty() || digits.size() > 10 || (digits.size() > 1 && digits[0] == '0')) return std::nullopt;
    uint64_t value = 0;
    for (char c : digits) {
      if (c < '0' || c > '9') return std::nullopt;
      value = value * 10 + static_cast<uint64_t>(c - '0');
      if (value > limit) return std::nullopt;
    }
    return static_cast<uint32_t>(value);
  };
  if (line.substr(0, 5) == "mute ") {
    if (auto v = flag(line.substr(5))) return Command{Kind::mute, *v, 0};
    return std::nullopt;
  }
  if (line.substr(0, 7) == "deafen ") {
    if (auto v = flag(line.substr(7))) return Command{Kind::deafen, *v, 0};
    return std::nullopt;
  }
  if (line.substr(0, 7) == "volume ") {
    if (auto v = uint_range(line.substr(7), static_cast<uint64_t>(max_volume)))
      return Command{Kind::volume, static_cast<int>(*v), 0};
    return std::nullopt;
  }
  if (line.substr(0, 12) == "anon_preset ") {
    if (auto v = uint_range(line.substr(12), static_cast<uint64_t>(max_anon_preset)))
      return Command{Kind::anon_preset, static_cast<int>(*v), 0};
    return std::nullopt;
  }
  if (line.substr(0, 11) == "anon_scope ") {
    const auto v = line.substr(11);
    if (v == "off") return Command{Kind::anon_scope, static_cast<int>(AnonScope::off), 0};
    if (v == "proximity") return Command{Kind::anon_scope, static_cast<int>(AnonScope::proximity), 0};
    if (v == "all") return Command{Kind::anon_scope, static_cast<int>(AnonScope::all), 0};
    return std::nullopt;
  }
  if (line.substr(0, 12) == "anon_engine ") {
    const auto v = line.substr(12);
    if (v == "auto") return Command{Kind::anon_engine, static_cast<int>(AnonEngine::auto_mode), 0};
    if (v == "neural") return Command{Kind::anon_engine, static_cast<int>(AnonEngine::neural), 0};
    if (v == "dsp") return Command{Kind::anon_engine, static_cast<int>(AnonEngine::dsp), 0};
    return std::nullopt;
  }
  if (line.substr(0, 10) == "anon_seed ") {
    if (auto v = uint_range(line.substr(10), 0xFFFFFFFFULL))
      return Command{Kind::anon_seed, 0, *v};
    return std::nullopt;
  }
  if (line.substr(0, 13) == "anon_preview ") {
    if (auto v = flag(line.substr(13))) return Command{Kind::anon_preview, *v, 0};
    return std::nullopt;
  }
  return std::nullopt;
}

enum class State { waiting, connecting, connected, disconnected, left };
inline const char *state_word(State s) {
  switch (s) {
  case State::waiting: return "waiting";
  case State::connecting: return "connecting";
  case State::connected: return "connected";
  case State::disconnected: return "disconnected";
  case State::left: return "left";
  }
  return "waiting";
}
inline std::string state_event(State s) { return prefix() + "voice " + state_word(s); }

inline std::string transport_event(std::string_view mode) {
  return prefix() + "transport " + std::string(mode);
}

inline std::string anon_status_event(std::string_view active_engine, int preset, AnonScope scope,
                                     bool preview, int latency_tenths_ms, bool gpu_ready) {
  const int p = std::clamp(preset, 0, max_anon_preset);
  const int lat = std::clamp(latency_tenths_ms, 0, 99999);
  return prefix() + "anon " + std::string(active_engine) + " " + std::to_string(p) + " " +
         anon_scope_word(scope) + " " + (preview ? "1" : "0") + " " + std::to_string(lat) + " " +
         (gpu_ready ? "1" : "0");
}

inline std::string settings_event(bool muted, bool deafened, int volume) {
  return prefix() + "settings " + (muted ? "1" : "0") + " " + (deafened ? "1" : "0") + " " + std::to_string(volume);
}

inline std::string speaking_event(int id, bool team, bool on, std::string_view name) {
  auto fitted = chat::fit(name, chat::max_name);
  if (fitted.text.empty()) fitted.text = "Player";
  return prefix() + "speaking " + std::to_string(id) + " " + (team ? "t" : "r") + " " + (on ? "1" : "0") + " " +
         chat::base64_encode(fitted.text);
}

// code: one of token_unreachable, token_refused, signin, discord. The text is
// a short reason for the launcher (an SDK error name or an HTTP status); never
// a token, key or URL.
inline std::string error_event(std::string_view code, std::string_view text) {
  return prefix() + "error " + std::string(code) + " " + chat::base64_encode(chat::fit(text, 200).text);
}

// What the player asked for (launcher controls merged with in-game Voice Panel
// overrides). Applied to the SDK client with the client-wide calls
// (Client::SetSelfMuteAll, SetSelfDeafAll, SetOutputVolume), which cover every
// call. Client is any type with those three members.
struct Settings {
  bool muted = false;
  bool deafened = false;
  int volume = default_volume;

  bool game_muted = false;
  bool game_deafened = false;
  std::optional<int> game_volume;

  bool applied_muted = false;
  bool applied_deafened = false;
  int applied_volume = default_volume;

  bool effective_muted() const { return muted || game_muted; }
  bool effective_deafened() const { return deafened || game_deafened; }
  int effective_volume() const { return game_volume.has_value() ? *game_volume : volume; }

  template <class Client>
  bool sync(Client &client) {
    bool changed = false;
    const bool em = effective_muted();
    if (em != applied_muted) {
      applied_muted = em;
      client.SetSelfMuteAll(em);
      changed = true;
    }
    const bool ed = effective_deafened();
    if (ed != applied_deafened) {
      applied_deafened = ed;
      client.SetSelfDeafAll(ed);
      changed = true;
    }
    const int ev = effective_volume();
    if (ev != applied_volume) {
      applied_volume = ev;
      client.SetOutputVolume(ev);
      changed = true;
    }
    return changed;
  }

  // Applies one launcher command; returns whether the launcher setting changed.
  // Leave and retry are the caller's.
  template <class Client>
  bool apply(const Command &c, Client &client) {
    switch (c.kind) {
    case Kind::mute:
      if (muted == (c.value != 0)) return false;
      muted = c.value != 0;
      sync(client);
      return true;
    case Kind::deafen:
      if (deafened == (c.value != 0)) return false;
      deafened = c.value != 0;
      sync(client);
      return true;
    case Kind::volume:
      if (volume == c.value) return false;
      volume = c.value;
      sync(client);
      return true;
    default:
      return false;
    }
  }

  void set_game_only(bool g_muted, bool g_deafened, std::optional<int> g_volume) {
    game_muted = g_muted;
    game_deafened = g_deafened;
    if (g_volume) game_volume = std::clamp(*g_volume, 0, max_volume);
    else game_volume.reset();
  }

  // Applies in-game Voice Panel overrides; returns whether any effective SDK
  // setting changed.
  template <class Client>
  bool apply_game(bool g_muted, bool g_deafened, std::optional<int> g_volume, Client &client) {
    set_game_only(g_muted, g_deafened, g_volume);
    return sync(client);
  }

  // After a new call starts or Discord reconnects: the effective settings again,
  // only where they differ from Discord's defaults.
  template <class Client>
  void reapply(Client &client) {
    applied_muted = effective_muted();
    applied_deafened = effective_deafened();
    applied_volume = effective_volume();
    if (applied_muted) client.SetSelfMuteAll(true);
    if (applied_deafened) client.SetSelfDeafAll(true);
    if (applied_volume != default_volume) client.SetOutputVolume(applied_volume);
  }

  std::string event() const { return settings_event(muted, deafened, volume); }
};

// Who is talking now, as the launcher sees it. Ids are handed out per run in
// the order players are first heard; you are always 0.
class Speakers {
public:
  explicit Speakers(uint64_t me = 0) : me_(me) {}
  void set_me(uint64_t me) { me_ = me; }

  // A speaking change from the SDK for one call. audible: whether this player
  // can hear that speaker now (the caller decides from the game's state).
  // Returns the line to send, or nothing when the launcher's view is unchanged.
  std::optional<std::string> update(uint64_t lobby, bool team, uint64_t user, bool speaking, bool audible,
                                    const std::string &name) {
    const Key key{lobby, user};
    const bool shown = speaking && (audible || user == me_);
    auto found = active_.find(key);
    if (shown == (found != active_.end())) return std::nullopt;
    if (shown) {
      active_[key] = Entry{team, name};
      return speaking_event(id(user), team, true, name);
    }
    const Entry was = found->second;
    active_.erase(found);
    return speaking_event(id(user), was.team, false, was.name);
  }

  // A call ended, or a speaker became inaudible: every shown speaker of that
  // call (or that user) goes quiet.
  std::vector<std::string> clear_lobby(uint64_t lobby) {
    std::vector<std::string> out;
    for (auto it = active_.begin(); it != active_.end();) {
      if (it->first.first == lobby) {
        out.push_back(speaking_event(id(it->first.second), it->second.team, false, it->second.name));
        it = active_.erase(it);
      } else ++it;
    }
    return out;
  }
  std::optional<std::string> quiet(uint64_t lobby, uint64_t user) {
    auto found = active_.find(Key{lobby, user});
    if (found == active_.end()) return std::nullopt;
    auto line = speaking_event(id(user), found->second.team, false, found->second.name);
    active_.erase(found);
    return line;
  }
  std::vector<std::string> clear_all() {
    std::vector<std::string> out;
    for (const auto &[key, entry] : active_) out.push_back(speaking_event(id(key.second), entry.team, false, entry.name));
    active_.clear();
    return out;
  }
  // (lobby, user) pairs shown now, for the caller's audibility checks.
  std::vector<std::pair<uint64_t, uint64_t>> shown() const {
    std::vector<std::pair<uint64_t, uint64_t>> out;
    for (const auto &[key, entry] : active_) out.push_back(key);
    return out;
  }
  bool any() const { return !active_.empty(); }

private:
  using Key = std::pair<uint64_t, uint64_t>;
  struct Entry {
    bool team = false;
    std::string name;
  };
  int id(uint64_t user) {
    if (user == me_ && me_ != 0) return 0;
    auto found = ids_.find(user);
    if (found != ids_.end()) return found->second;
    const int next = static_cast<int>(ids_.size()) + 1;
    ids_[user] = next;
    return next;
  }
  uint64_t me_;
  std::map<Key, Entry> active_;
  std::map<uint64_t, int> ids_;
};

// One token fetch's outcome.
enum class Fetch { token, pending, unreachable, refused, unreadable };

// Turns token fetch outcomes into at most one error line per failure streak.
// A fetch that brings a token (or a "not ready yet" answer) ends the streak.
class TokenHealth {
public:
  std::optional<std::string> record(Fetch outcome, int http_status = 0) {
    if (outcome == Fetch::token || outcome == Fetch::pending) {
      failures_ = 0;
      reported_ = false;
      return std::nullopt;
    }
    if (++failures_ < token_failures_reported || reported_) return std::nullopt;
    reported_ = true;
    if (outcome == Fetch::unreachable) return error_event("token_unreachable", "no answer");
    if (outcome == Fetch::refused)
      return error_event("token_refused", "HTTP " + std::to_string(http_status));
    return error_event("token_refused", "unreadable answer");
  }
  // "retry": the next failure is reported again at once.
  void retry() {
    failures_ = token_failures_reported - 1;
    reported_ = false;
  }
  bool failing() const { return reported_; }

private:
  int failures_ = 0;
  bool reported_ = false;
};

// The HTTP status of the token address, as a fetch outcome before the body is read.
constexpr Fetch classify_status(int status) {
  if (status == 0) return Fetch::unreachable;
  if (status == 200 || status == 202) return Fetch::token; // the body decides token or pending
  return Fetch::refused;
}

} // namespace civ13::voice::controls

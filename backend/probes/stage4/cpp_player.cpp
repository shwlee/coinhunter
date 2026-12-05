#include <cstdint>
#include <cstdlib>
#include <cstdio>
#include <new>
#include <vector>

static int construction_count = 0, initialization_count = 0, guards = 0, allocated = 0;
static int input[1204];
static const char* last_allocation = nullptr;
struct Guard {
  std::vector<char> data;
  Guard() : data(1024 * 1024) { last_allocation = data.data(); data[0] = 1; ++guards; allocated += data.size(); }
  ~Guard() { --guards; allocated -= data.size(); }
};
struct Player {
  int call_count = 0, saved_value = 0, column = 0;
  Player() { ++construction_count; }
  void initialize(int columns, int rows) { column = columns; ++initialization_count; }
  const char* getName() { return "stage4-cpp"; }
  __attribute__((noinline)) int recurse(int depth) {
    volatile char scratch[4096];
    scratch[depth & 4095] = static_cast<char>(depth);
    return depth == 100000 ? scratch[0] : recurse(depth + 1) + scratch[depth & 4095];
  }
  int move(int operation, int size, int position) {
    ++call_count;
    volatile int checkpoint[1024];
    checkpoint[0] = operation;
    if (operation == 1) { saved_value = 3; while (true) ++checkpoint[0]; }
    if (operation == 2) {
      saved_value = 3;
      try { while (true) ++checkpoint[0]; }
      catch (...) { while (true) ++checkpoint[0]; }
    }
    if (operation == 3) { saved_value = 3; Guard guard; while (true) ++checkpoint[0]; }
    if (operation == 4) { saved_value = 3; volatile std::uint64_t sum = 0; for (std::uint64_t i = 0; i < 10000000000ULL; ++i) sum += i; return 2; }
    if (operation == 5) return recurse(0);
    if (operation == 6) { try { std::vector<char> large(40 * 1024 * 1024); last_allocation = large.data(); return large[0]; } catch (const std::bad_alloc&) { return -1; } }
    if (operation == 7) { int sum = position; for (int i = 0; i < size + 4; ++i) sum += input[i]; saved_value = sum; return sum & 3; }
    if (operation == 8) { Guard guard; return 2; }
    if (operation == 9) { auto* file = std::fopen("artifacts/runner-stage4/probe-sentinel.txt", "r"); if (!file) return 0; std::fclose(file); return 1; }
    return saved_value == 3 ? 3 : 2;
  }
};
static Player player;
extern "C" {
__attribute__((export_name("initialize_player"))) void initialize_player(int c, int r) { player.initialize(c, r); }
__attribute__((export_name("move_next"))) int move_next(int operation, int size, int position) { return player.move(operation, size, position); }
__attribute__((export_name("input_buffer"))) int* input_buffer() { return input; }
__attribute__((export_name("get_name"))) const char* get_name() { return player.getName(); }
__attribute__((export_name("calls"))) int calls() { return player.call_count; }
__attribute__((export_name("saved"))) int saved() { return player.saved_value; }
__attribute__((export_name("constructions"))) int constructions() { return construction_count; }
__attribute__((export_name("initializations"))) int initializations() { return initialization_count; }
__attribute__((export_name("outstanding_guards"))) int outstanding_guards() { return guards; }
__attribute__((export_name("live_bytes"))) int live_bytes() { return allocated; }
__attribute__((export_name("last_buffer"))) const char* last_buffer() { return last_allocation; }
}

// Duck #300。固定版 CM4 の位置制御と直列化だけを呼び出すオフライン比較。通信しない。
// 展開・ビルド・実行手順: issue-300-command-prediction-experiment.md
#define main unused_cm4_entry
#include "cm4/bridge/cm4_sim.cpp"
#undef main

#include <algorithm>
#include <array>
#include <cmath>
#include <complex>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <iomanip>
#include <sstream>
#include <stdexcept>
#include <string>
#include <utility>
#include <vector>
#include <openssl/evp.h>

using Vec = std::complex<double>;
constexpr long long start = 1'000'000'000;
constexpr int finish = 4800, stopAt = 3500;
struct State { Vec p, v; };  // m, m/s

static const bool obstructed = std::getenv("BLOCKED") != nullptr;
static const int phase = std::getenv("PHASE") ? std::stoi(std::getenv("PHASE")) : 0;

// 誤差が最小となる時刻差。速度が変わる複数区間をまとめて扱い、位置の一定誤差を混ぜない。
struct Delay {
    std::array<double, 201> cost{};
    std::vector<int> times;

    void add(const std::vector<State>& truth, int ms, Vec speed) {
        if (ms < 100 || ms > finish - 100) return;
        if (!times.empty() && ms <= times.back()) throw std::runtime_error("time order");
        times.push_back(ms);
        for (int lag = -100; lag <= 100; ++lag) {
            cost[lag + 100] += std::norm(speed - 1000. * truth[ms - lag].v);
        }
    }

    int milliseconds() const {
        return int(std::min_element(cost.begin(), cost.end()) - cost.begin()) - 100;
    }
};

static std::pair<Delay, Delay> evaluate(const std::vector<State>& truth, const char* path) {
    std::ifstream data(path);
    std::string line;
    Delay capture, display;
    Vec prev{};
    int jumps = 0, atRest = 0;
    double position2 = 0, velocity2 = 0, stepMax = 0, postStop = 0, rest2 = 0;
    double blockedError = 0, blockedSpeed = 0, blockedTail = 0;
    if (!std::getline(data, line)) throw std::runtime_error(path);
    while (std::getline(data, line)) {
        std::istringstream in(line);
        std::string name, team, stage;
        long long src, query;
        int index, camera, id;
        double x, y, vx, vy;
        if (!(in >> name >> index >> src >> query >> camera >> team >> id >> stage >> x >> y >> vx >> vy)
            || name != "A" || team != "B" || id != 2) throw std::runtime_error("invalid TSV");
        if (stage != "out") continue;
        Vec speed(vx, vy);
        // 照会では前の出力を持ち越す行も含む。撮影時の評価では新規の確定出力だけを使う。
        display.add(truth, int((query - start) / 1'000'000), speed);
        if (src == 0) continue;
        int ms = int((src - start) / 1'000'000);
        if (ms < 100 || ms > finish - 100) continue;
        capture.add(truth, ms, speed);
        Vec error = Vec(x, y) - 1000. * truth[ms].p;
        position2 += std::norm(error);
        velocity2 += std::norm(speed - 1000. * truth[ms].v);
        if (capture.times.size() > 1) {
            stepMax = std::max(stepMax, std::abs(error - prev));
            jumps += std::abs(error - prev) > 100;
        }
        if (ms >= stopAt && std::abs(truth[ms].v) < .005) {
            postStop = std::max(postStop, std::abs(error));
            rest2 += std::norm(error);
            ++atRest;
        }
        if (obstructed && ms >= 400 && ms < 1150) {
            blockedError = std::max(blockedError, std::abs(error));
            blockedSpeed = std::max(blockedSpeed, std::abs(speed));
            if (ms >= 700) blockedTail = std::max(blockedTail, std::abs(speed));
        }
        prev = error;
    }
    size_t count = capture.times.size();
    if (!data.eof() || !count || !atRest || display.times.empty()) throw std::runtime_error("missing output");
    std::printf("%s samples=%zu velocity_lag_ms=%d position_rmse_mm=%.3f velocity_rmse_mm_s=%.3f "
                "max_step_error_mm=%.3f jumps=%d post_stop_max_mm=%.3f rest_rms_mm=%.3f "
                "block_error_mm=%.3f block_speed_mm_s=%.3f late_block_mm_s=%.3f "
                "query_samples=%zu query_lag_ms=%d\n",
                path, count, capture.milliseconds(), std::sqrt(position2/count), std::sqrt(velocity2/count),
                stepMax, jumps, postStop, std::sqrt(rest2/atRest), blockedError, blockedSpeed,
                blockedTail, display.times.size(), display.milliseconds());
    return {capture, display};
}

// 同じ入力を作成時と評価時の両方で再計算。追跡器が出力した値を模擬機体へは戻さない。
int main(int argc, char** argv) {
    bool fixture = argc == 2 && std::string(argv[1]) == "--fixture";
    if (!fixture && argc != 5 && argc != 7) return 2;
    int delay = fixture ? 0 : std::stoi(argv[1]), offset = fixture ? 0 : std::stoi(argv[2]);
    int noise = fixture ? 0 : std::stoi(argv[3]), drop = fixture ? 0 : std::stoi(argv[4]);
    if (delay < 0 || delay > 200 || offset < -200 || offset > 200) return 2;
    std::ofstream vision, commands;
    if (argc == 5) {
        vision.open("input.tsv");
        commands.open("cm4.tsv");
        vision << "case\tstep\tsource_ns\tquery_ns\tcamera\tteam\tid\tx_mm\ty_mm\tangle_rad\n"
               << std::setprecision(12);
        commands << "case\teffective_ns\tteam\tpayload_base64\n";
    }
    std::vector<State> truth(finish + 1);
    std::vector<Vec> demand(finish + 1);
    int frame = 0;
    for (int t = 0; t <= finish; ++t) {
        const auto [p, v] = truth[t];
        RobotCommandV2 request{};
        request.control_mode = POSITION_TARGET_WITH_TERMINAL_VELOCITY_MODE;
        request.is_vision_available = true;
        request.acceleration_limit = 4;
        request.linear_velocity_limit = t < stopAt ? 1.2f : 0;
        Vec goal = t < 400 ? Vec(0, 0) : t < 1000 ? Vec(1.5, 0) :
                   t < 2600 ? Vec(.46, 1.5) : Vec(-.9, 1.55);
        if (fixture) goal = Vec(.6, .8);
        request.target_global_pos[0] = goal.real();
        request.target_global_pos[1] = goal.imag();
        RobotCommandSerializedV2 raw{};
        RobotCommandSerializedV2_serialize(&raw, &request);
        RobotState robot{};
        std::memcpy(robot.command, raw.data, 64);
        robot.has_feedback = true;
        orion::PositionControllerInput input{};
        fillCommandFields(&input, RobotCommandSerializedV2_deserialize(&raw));
        robot.feedback_pos[0] = input.current_pos[0] = p.real();
        robot.feedback_pos[1] = input.current_pos[1] = p.imag();
        input.has_feedback = input.has_command = true;
        input.now_ms = input.command_time_ms = input.feedback_time_ms = t;
        const auto control = orion::computePositionControl(input, {});
        if (control.stop_emergency) throw std::runtime_error("emergency");
        demand[t] = std::polar(double(control.polar_velocity_r), double(control.polar_velocity_theta));
        if (t < finish) {
            // Duck の予測式とは別に、一次遅れと加減速の限界を持つ模擬機体を 1 ms ずつ進める。
            Vec target = demand[std::max(0, t - delay)];
            Vec acceleration = (target - v) / .030;
            double limit = std::abs(target) < std::abs(v) ? 5.2 : 3.7;
            if (std::abs(acceleration) > limit) acceleration *= limit / std::abs(acceleration);
            truth[t + 1] = obstructed && t < 1150 ? State{} : State{p + v * .001, v + acceleration * .001};
        }
        if (argc == 7) continue;
        if (t == (frame * 1000 + 30) / 60) {
            const auto ns = start + t * 1'000'000LL;
            Vec noiseMm = double(noise) * Vec(std::sin(1.3 * frame + .5 * phase), std::cos(2.7 * frame + .29 * phase));
            Vec mm = p * 1000. + noiseMm;
            vision << "A\t" << ++frame << '\t' << ns << '\t' << ns << "\t0\tB\t2\t"
                   << mm.real() << '\t' << mm.imag() << "\t0\n";
        }
        if (drop && (t % 5 == 0 || (t % 650 >= 400 && t % 650 < 455))) continue;
        uint8_t packet[kPacketSize]{};
        for (int i = 0; i < kRobotSlots; ++i) packet[i * kSlotSize] = kEmptySlotRobotId;
        packet[2 * kSlotSize] = 2;
        buildSlot(packet + 2 * kSlotSize + 1, robot, control, fixture ? 9 : t % 201, true);
        if (fixture) return std::fwrite(packet, 1, kPacketSize, stdout) == kPacketSize ? 0 : 1;
        unsigned char base64[1024];
        EVP_EncodeBlock(base64, packet, kPacketSize);
        commands << "A\t" << start + (t + delay + offset) * 1'000'000LL << "\tB\t" << base64 << '\n';
    }
    if (argc == 7) {
        auto a = evaluate(truth, argv[5]);
        auto b = evaluate(truth, argv[6]);
        return a.first.times != b.first.times || a.second.times != b.second.times;
    }
    vision.close();
    commands.close();
    return !vision || !commands;
}

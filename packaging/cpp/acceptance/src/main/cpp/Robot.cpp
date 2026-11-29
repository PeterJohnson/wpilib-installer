#include <string_view>
#include <catch2/catch_session.hpp>
#include <catch2/catch_test_macros.hpp>
#include <wpi/commands2/CommandScheduler.hpp>
#include <wpi/framework/RobotBase.hpp>
#include <wpi/framework/TimedRobot.hpp>
#include <wpi/hal/HAL.h>

class Robot : public wpi::TimedRobot {
 public:
  void RobotPeriodic() override { wpi::cmd::CommandScheduler::GetInstance().Run(); }
};

TEST_CASE("Installed native HAL and command scheduler work") {
  REQUIRE(HAL_Initialize());
  wpi::cmd::CommandScheduler::GetInstance().Run();
  HAL_Shutdown();
}

int main(int argc, char** argv) {
  if (argc == 2 && std::string_view(argv[1]) == "--sdk-test") {
    return Catch::Session().run();
  }
  return wpi::StartRobot<Robot>();
}

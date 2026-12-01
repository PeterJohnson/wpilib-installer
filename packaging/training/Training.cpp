#ifdef WPILIB_TRAINING_SUPPORT
#include <catch2/catch_test_macros.hpp>
#include <wpi/hal/HAL.h>
#include <wpi/romi/RomiGyro.hpp>
#include <wpi/xrp/XRPGyro.hpp>

TEST_CASE("Installed Romi and XRP APIs use the simulated host HAL") {
  REQUIRE(HAL_Initialize());
  {
    wpi::romi::RomiGyro romi;
    wpi::xrp::XRPGyro xrp;
    REQUIRE(romi.GetAngle().value() == 0.0);
    REQUIRE(xrp.GetAngle().value() == 0.0);
    REQUIRE(romi.GetRate().value() == 0.0);
    REQUIRE(xrp.GetRate().value() == 0.0);
  }
  HAL_Shutdown();
}
#endif

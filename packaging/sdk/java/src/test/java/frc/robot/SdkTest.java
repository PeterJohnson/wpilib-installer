package frc.robot;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertTrue;

import org.junit.jupiter.api.Test;
import org.wpilib.hardware.hal.HAL;
import org.wpilib.math.geometry.Pose2d;
import org.wpilib.math.geometry.Rotation2d;

class SdkTest {
    @Test
    void installedHostNativeLibrariesCanInitialize() {
        // This is the simulated host HAL; no robot or simulation GUI is started.
        // Always shut it down so its native threads cannot outlive the test.
        try {
            assertTrue(HAL.initialize());
        } finally {
            HAL.shutdown();
        }
    }

    @Test
    void robotProjectCanUseWpilibMath() {
        var pose = new Pose2d(2.0, 3.0, new Rotation2d());
        assertEquals(2.0, pose.getX());
        assertEquals(3.0, pose.getY());
    }
}

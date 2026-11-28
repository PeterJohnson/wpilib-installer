package frc.robot;

import static org.junit.jupiter.api.Assertions.assertEquals;

import org.junit.jupiter.api.Test;
import org.wpilib.math.geometry.Pose2d;
import org.wpilib.math.geometry.Rotation2d;

class SdkTest {
    @Test
    void robotProjectCanUseWpilibMath() {
        var pose = new Pose2d(2.0, 3.0, new Rotation2d());
        assertEquals(2.0, pose.getX());
        assertEquals(3.0, pose.getY());
    }
}

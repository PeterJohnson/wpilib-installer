package frc.robot;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertTrue;

import org.junit.jupiter.api.Test;
import org.wpilib.hardware.hal.HAL;
import org.wpilib.romi.RomiGyro;
import org.wpilib.xrp.XRPGyro;

class TrainingTest {
    @Test
    void installedTrainingApisUseTheSimulatedHal() {
        assertTrue(HAL.initialize());
        var romi = new RomiGyro();
        var xrp = new XRPGyro();
        try {
            assertEquals(0.0, romi.getAngle());
            assertEquals(0.0, xrp.getAngle());
            assertEquals(0.0, romi.getRate());
            assertEquals(0.0, xrp.getRate());
        } finally {
            xrp.close();
            romi.close();
            HAL.shutdown();
        }
    }
}

# Romi and XRP support

The training recipe packages `org.wpilib.support.romi` and
`org.wpilib.support.xrp` as independently selectable core publisher components.
Each requires the exact tested `org.wpilib.sdk.common` version. Neither pulls in
a language SDK, editor or separate runtime by itself. A selected Java/C++ workload
provides the language tools used with these optional components.

`../wpilib-training-lock.json` pins the original alpha-7 and alpha-8 installer
archives for Linux x64, Windows x64 and both macOS architectures. Each target has
27 selected original files: Java libraries/sources/API archives, C++ headers and
native archives, the XRP simulation client, Maven metadata and both vendor
JSON descriptors. Normalization preserves those bytes and adds pinned upstream
WPILib notices under each component's own license directory. Native libraries
remain inside their original Maven archives; GradleRIO extracts the selected
configuration when building a user project. Hardware acceptance is separate.

```sh
python -m installer_tooling.training_packages import-legacy \
  --release v2027.0.0-alpha-8 --target linux-x64 --output build/training-inputs
python -m installer_tooling.training_packages package \
  --release v2027.0.0-alpha-8 --target linux-x64 --inputs build/training-inputs \
  --revision 1 --output build/training-release
```

Producer CI supplies the same Maven and vendor-descriptor paths to `normalize`,
then invokes `package` or the `package-training` composite action. Extra producer
outputs are ignored; every selected byte must match the reviewed lock. The result
is a core fragment: compose it with the SDK, C++ libraries, native tools and API
documentation before publishing the complete core catalog. It must not replace
that catalog by itself. Changes to bytes, dependencies or signed metadata require
new component versions. Initial versions are `2027.0.7.1` and `2027.0.8.1`.

The SDK acceptance workflow installs training support independently, verifies its
shared-SDK dependency, upgrades the complete installed cohort and removes then
reinstalls both components from retained caches. Its Java acceptance copies the
installed vendor descriptors into a fresh project and resolves the vendor Java
libraries and XRP simulation archives offline. Its C++ acceptance links and runs
both training gyro APIs against the simulated host HAL in debug and release
builds. The existing Systemcore cross-build continues to exercise the base SDK;
training API execution is a host simulation check, not a robot deployment test.

Local alpha-8 Java and C++ functional checks pass with Docker networking disabled
and fresh Gradle caches. Eight Linux native lifecycle checks also pass offline with the real shared SDK: dependency selection/protection, retained-cache removal/reinstallation and uninstall preserving user data. Source/legacy equivalence and package handoffs are checked
on all four target layouts. Native lifecycle and final CI results are recorded
separately from recipe and build checks in the production-readiness plan.

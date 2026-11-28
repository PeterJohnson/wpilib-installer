# Package dependency contract

Dependencies map component IDs to one of three constraint forms:

```json
{
  "dependencies": {
    "org.example.runtime": {"minimum": "3.12.0", "maximum_exclusive": "3.13.0"},
    "org.example.sdk.common": {"exact": "2027.0.8.2"},
    "org.example.tools": "1.0.0"
  }
}
```

The historical string means an inclusive minimum. An `exact` object pins a tested package version. A range includes its minimum and excludes its upper bound. Objects must contain exactly the shown keys; unknown operators, missing bounds, empty/reversed ranges and non-string versions are rejected. Versions have one to four ASCII numeric parts, each at most 2,147,483,647; omitted trailing parts are zero for comparison. Versions are installer component versions, not Maven, Python or SemVer expressions.

Publisher validation, cross-publisher bundle selection and native installation planning use the same contract. The bounded search chooses the newest compatible publisher snapshot combination using registry precedence and retained history. It can hold back a newer runtime when a consumer excludes it. The client validates every resulting installed package, including packages not selected for update. An incompatible partial upgrade fails before Qt starts, with the dependent component identified. The user must select a compatible dependent update as well; the client does not silently broaden approval to reverse dependencies or downgrade installed packages. The verified review plan binds the constraints and full resulting set.

The full constraint is signed in the package record. Qt's index carries one minimum predicate (`id->=version`) per dependency, using the exact version or range minimum as its lower bound. The client checks this projection against the authenticated record, then enforces the complete constraint before Qt runs. Qt provides execution ordering, not the compatibility decision. Although [Qt IFW documents comparison operators](https://doc.qt.io/qtinstallerframework/ifw-component-description.html#component-dependencies), native online acceptance found that two predicates for one component reselected already-installed dependencies during an unrelated installation. The single-predicate projection avoids those unintended reinstalls. Native online acceptance covers installing a newly discovered publisher with only its selected archives materialized.

Historical minimum-only bundles remain supported. Old clients that only understand string values reject structured constraints; they cannot silently interpret them as minimum-only. Production activation must deliver a client with this contract before publishing structured dependencies. Publisher metadata changes require a new component version even if payload bytes are unchanged.

The first real Java SDK recipe pins its tested JDK/Gradle/GradleRIO/shared-SDK closure exactly. The format does not infer season, controller ABI or Python ABI compatibility from names: producers must encode reviewed versions or ranges, and validate each target's functional closure. Named cohorts, optional dependencies, alternatives and arbitrary version unions are not implemented. Concrete constraints remain required before the rest of the draft catalog can be activated.

Publisher and native core tests consume the same boundary and malformed-input vectors. Tests cover cross-repository holdback, absence of any compatible set, and a partial upgrade conflicting with an installed consumer. Real SDK acceptance rejects a shared-SDK-only upgrade, verifies the original files/inventory are intact, then installs and compiles the complete matched upgrade offline.

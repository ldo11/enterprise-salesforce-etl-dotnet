# JUnit 5 (Java / Kotlin) Adapter

Default adapter for Maven and Gradle JVM services and libraries.

## 1. Traceability Tagging Convention

Java method identifiers cannot hold brackets; place `[REQ-###][TC-###]` in `@DisplayName(...)` (or via a composed `@Tag` / custom annotation + Surefire display name reporting):

```java
@Test
@DisplayName("[REQ-001][TC-001] creates a task with valid title")
void createsTaskWithValidTitle() {
    // ...
}
```

> **Note on Maven Surefire XML**: Standard Surefire writes the Java method name to `<testcase name="...">` unless `usePhrasedTestCaseMethodName` is enabled in `maven-surefire-plugin` >= 3.0.0 (`statelessTestsetReporter` with `<usePhrasedTestCaseMethodName>true</usePhrasedTestCaseMethodName>`). Enable that setting so `[REQ-###][TC-###]` appears verbatim in the generated XML!

## 2. Maven Surefire Configuration (`pom.xml`)

```xml
<plugin>
  <groupId>org.apache.maven.plugins</groupId>
  <artifactId>maven-surefire-plugin</artifactId>
  <version>3.2.5</version>
  <configuration>
    <reportsDirectory>${project.basedir}/quality/results</reportsDirectory>
    <statelessTestsetReporter implementation="org.apache.maven.plugin.surefire.extensions.junit5.JUnit5Xml30StatelessReporter">
      <usePhrasedTestCaseMethodName>true</usePhrasedTestCaseMethodName>
    </statelessTestsetReporter>
  </configuration>
</plugin>
```

## 3. Gradle Equivalent (`build.gradle.kts`)

```kotlin
tasks.test {
    useJUnitPlatform()
    reports.junitXml.outputLocation.set(layout.projectDirectory.dir("quality/results"))
}
```

For Gradle versions whose XML reporter emits method names instead of `@DisplayName`, add a custom `TestListener` or JUnit 5 `TestExecutionListener` emitting `<property name="tc_id" value="..."/>` or use Surefire/Gradle XML display-name reporting plugins.

## 4. `blocked` Mapping

Use `Assumptions.assumeTrue(false, "BLOCKED: external dependency unavailable")` so JUnit writes a `<skipped>` element containing `BLOCKED`, which `quality.py` classifies as `blocked`.

See reference files in `examples/automation/junit/`.

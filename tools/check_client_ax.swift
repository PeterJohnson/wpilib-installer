// External macOS accessibility acceptance. Compile with the host Xcode swiftc;
// this helper is test tooling and is not shipped with the installer.
import ApplicationServices
import CryptoKit
import Darwin
import Foundation

struct CheckFailure: Error, CustomStringConvertible {
    let description: String
}
func require(_ condition: Bool, _ message: String) throws {
    if !condition { throw CheckFailure(description: message) }
}
func attribute(_ element: AXUIElement, _ name: String) -> CFTypeRef? {
    var result: CFTypeRef?
    let error = AXUIElementCopyAttributeValue(element, name as CFString, &result)
    return error == .success ? result : nil
}
func text(_ element: AXUIElement, _ name: String) -> String? {
    return attribute(element, name) as? String
}
func children(_ element: AXUIElement) -> [AXUIElement] {
    return attribute(element, kAXChildrenAttribute) as? [AXUIElement] ?? []
}
func find(_ root: AXUIElement, _ title: String, role: String? = nil) throws -> AXUIElement? {
    var pending = [(root, 0)]
    var visited = 0
    while let (node, depth) = pending.popLast() {
        visited += 1
        try require(visited <= 2000 && depth <= 64, "Unbounded accessibility tree")
        if text(node, kAXTitleAttribute) == title && (role == nil || text(node, kAXRoleAttribute) == role) {
            return node
        }
        pending.append(contentsOf: children(node).map { ($0, depth + 1) })
    }
    return nil
}
func press(_ element: AXUIElement) throws {
    let error = AXUIElementPerformAction(element, kAXPressAction as CFString)
    try require(error == .success, "Accessible press failed: \(error.rawValue)")
}
func settable(_ element: AXUIElement, _ name: String) -> Bool {
    var result = DarwinBoolean(false)
    return AXUIElementIsAttributeSettable(element, name as CFString, &result) == .success && result.boolValue
}
func childProcess(_ parent: Int32) throws -> Int32? {
    let command = Process()
    command.executableURL = URL(fileURLWithPath: "/usr/bin/pgrep")
    command.arguments = ["-P", String(parent)]
    let pipe = Pipe()
    command.standardOutput = pipe
    command.standardError = FileHandle.nullDevice
    try command.run()
    let data = pipe.fileHandleForReading.readDataToEndOfFile()
    command.waitUntilExit()
    let pids = String(decoding: data, as: UTF8.self).split(whereSeparator: { $0.isWhitespace }).compactMap { Int32($0) }
    try require(pids.count <= 1, "Unexpected multiple launcher children")
    return pids.first
}

var options: [String: String] = [:]
let args = Array(CommandLine.arguments.dropFirst())
guard args.count % 2 == 0 else { fatalError("Expected --app PATH --work PATH --report PATH") }
for index in stride(from: 0, to: args.count, by: 2) { options[args[index]] = args[index + 1] }
guard let appPath = options["--app"], let workPath = options["--work"], let reportPath = options["--report"] else {
    fatalError("Expected --app PATH --work PATH --report PATH")
}
let files = FileManager.default
let work = URL(fileURLWithPath: workPath).standardizedFileURL
let reportURL = URL(fileURLWithPath: reportPath).standardizedFileURL
let executable = URL(fileURLWithPath: appPath).standardizedFileURL
let installation = work.appendingPathComponent("installation")
var report: [String: Any] = ["schema": 1, "bridge": "macOS AX", "status": "failed"]
#if arch(arm64)
report["platform"] = "macos-arm64"
#else
report["platform"] = "macos-x64"
#endif
var checks: [String] = []
var launcher: Process?
var guiPid: Int32?
var exitCode: Int32 = 1

func waitFor<T>(_ description: String, _ find: () throws -> T?) throws -> T {
    let deadline = Date().addingTimeInterval(30)
    while Date() < deadline {
        if let process = launcher { try require(process.isRunning, "Application exited before \(description)") }
        if let found = try find() { return found }
        Thread.sleep(forTimeInterval: 0.1)
    }
    throw CheckFailure(description: "Timed out waiting for \(description)")
}

do {
    try require(!files.fileExists(atPath: work.path), "Requires a fresh work directory")
    try files.createDirectory(at: work, withIntermediateDirectories: true)
    let binary = try Data(contentsOf: executable)
    report["application_sha256"] = SHA256.hash(data: binary).map { String(format: "%02x", $0) }.joined()
    let trusted = AXIsProcessTrusted()
    report["accessibility_client_authorized"] = trusted
    if !trusted {
        report["status"] = "blocked"
        throw CheckFailure(description: "macOS has not authorized this test process as an accessibility client. Grant Accessibility access on a test host; this harness does not prompt or change TCC permissions.")
    }
    let config = work.appendingPathComponent("network.json")
    let configData = Data("{\"schema\":1,\"proxy_mode\":\"manual\",\"proxy_url\":\"http://proxy.example.org:8080\"}".utf8)
    try configData.write(to: config)
    let log = work.appendingPathComponent("application.log")
    _ = files.createFile(atPath: log.path, contents: nil)
    let output = try FileHandle(forWritingTo: log)
    defer { try? output.close() }
    let process = Process()
    process.executableURL = executable
    process.arguments = ["--root", installation.path]
    var environment = ProcessInfo.processInfo.environment.filter { !$0.key.hasPrefix("WPILIB_") }
    environment["WPILIB_NETWORK_CONFIG"] = config.path
    environment["WPILIB_PROXY_USER"] = "ax-fixture"
    environment["WPILIB_PROXY_PASSWORD"] = "disposable-ax-password"
    process.environment = environment
    process.standardOutput = output
    process.standardError = output
    try process.run()
    launcher = process
    guiPid = try waitFor("private GUI process") { try childProcess(process.processIdentifier) }
    let app = AXUIElementCreateApplication(guiPid!)
    AXUIElementSetMessagingTimeout(app, 3)
    let window = try waitFor("native application window") { try find(app, "WPILib Manager", role: kAXWindowRole) }
    checks.append("native-application-registered")
    let folder = try waitFor("named installation folder") { try find(window, "Installation folder", role: kAXTextFieldRole) }
    try require(settable(folder, kAXValueAttribute), "Installation folder is not accessibly editable")
    try require(text(folder, kAXValueAttribute) == installation.path, "Incorrect installation folder value")
    try require(text(folder, kAXSubroleAttribute) != kAXSecureTextFieldSubrole, "Ordinary installation folder has a password subrole")
    checks.append("named-editable-installation-folder")
    guard let network = try find(window, "Network settings…", role: kAXButtonRole) else {
        throw CheckFailure(description: "Missing accessible network settings action")
    }
    try press(network)
    let dialog = try waitFor("network settings dialog") { try find(app, "Network settings", role: kAXWindowRole) }
    checks.append("external-action-opens-dialog")
    let password = try waitFor("named password field") { try find(dialog, "Proxy password for this session", role: kAXTextFieldRole) }
    try require(settable(password, kAXValueAttribute), "Password has no accessible editing")
    try require((text(password, kAXValueAttribute) ?? "").isEmpty, "Password readable through macOS AX")
    let setError = AXUIElementSetAttributeValue(password, kAXValueAttribute as CFString, "replacement-ax-fixture" as CFString)
    try require(setError == .success, "Accessible password editing failed")
    try require((text(password, kAXValueAttribute) ?? "").isEmpty, "Edited password readable through macOS AX")
    try require(children(password).isEmpty, "Password exports template children")
    report["password_subrole"] = text(password, kAXSubroleAttribute) ?? ""
    try require(text(password, kAXSubroleAttribute) == kAXSecureTextFieldSubrole, "Password lacks the native protected subrole")
    checks.append("password-has-native-protected-role")
    checks.append("password-editable-without-value-readback")
    guard let cancel = try find(dialog, "Cancel", role: kAXButtonRole) else {
        throw CheckFailure(description: "Missing accessible cancel action")
    }
    try press(cancel)
    let _: Bool = try waitFor("dialog dismissal") {
        return try find(app, "Network settings", role: kAXWindowRole) == nil ? true : nil
    }
    try require(try Data(contentsOf: config) == configData, "Cancel saved network settings")
    try require(!files.fileExists(atPath: installation.path), "Accessibility check modified installation")
    checks.append("external-cancel-preserves-settings")
    report["status"] = "passed"
    exitCode = 0
} catch {
    report["error"] = String(describing: error)
}
// Kill only processes started by this probe. Normal test actions never apply packages.
if let pid = guiPid { kill(pid, SIGTERM) }
if let process = launcher, process.isRunning {
    process.terminate()
    let deadline = Date().addingTimeInterval(5)
    while process.isRunning && Date() < deadline { Thread.sleep(forTimeInterval: 0.1) }
    if process.isRunning { kill(process.processIdentifier, SIGKILL) }
    process.waitUntilExit()
}
report["checks"] = checks
do {
    try files.createDirectory(at: reportURL.deletingLastPathComponent(), withIntermediateDirectories: true)
    let data = try JSONSerialization.data(withJSONObject: report, options: [.prettyPrinted, .sortedKeys])
    try data.write(to: reportURL)
    print(String(decoding: data, as: UTF8.self))
} catch { fputs("Could not write accessibility report: \(error)\n", stderr) }
exit(exitCode)

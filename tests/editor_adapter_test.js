'use strict';
const fs = require('fs');
const path = require('path');
const vm = require('vm');
const assert = require('assert');
const source = fs.readFileSync(process.argv[2], 'utf8');
const names = ['glass', 'outlineviewer', 'sysid', 'datalogtool', 'wpical', 'elastic', 'advantagescope'];
async function fixture(platform, options = {}) {
  const paths = platform === 'win32' ? path.win32 : path.posix;
  const root = platform === 'win32' ? 'C:\\SDK with spaces % & symbols' : '/SDK with spaces % & symbols';
  const registered = [], calls = [], warnings = [];
  const api = {getUtilitiesAPI: () => ({getWPILibHomeDir: () => root}),
    getToolAPI: () => ({addTool: tool => registered.push(tool)})};
  let deactivated = false;
  const exports = {};
  const modules = {
    './out/extension.js': {activate: async () => api, deactivate: () => {deactivated = true;}},
    fs: {promises: {
      stat: async file => {assert.equal(file, paths.join(root, '.wpilib-manager.json'));
        return {isFile: () => true, size: options.oversized ? 65 * 1024 * 1024 : 1000};},
      readFile: async () => options.invalid ? 'private-invalid-input' : JSON.stringify({packages:
        Object.fromEntries((options.names || names).map(name => ['org.wpilib.' + name, {}]))})
    }},
    path: paths,
    child_process: {execFile: (file, args, config, callback) => {
      calls.push({file, args, config});
      callback(options.failure ? new Error('failed') : null, options.badResponse ? 'invalid' : '{"status":"ok"}');
    }}
  };
  vm.runInNewContext(source, {exports, require: name => {assert(name in modules);return modules[name];},
    process: {platform}, console: {warn: text => warnings.push(text)}});
  assert.strictEqual(await exports.activate({}), api);
  exports.deactivate();assert(deactivated);
  return {registered, calls, warnings, root, paths};
}
(async () => {
  for (const platform of ['linux', 'darwin', 'win32']) {
    const result = await fixture(platform);
    assert.equal(result.registered.length, 7);
    for (let i = 0; i < names.length; ++i) {
      assert(await result.registered[i].runTool());
      const call = result.calls[i];
      assert.equal(call.file, result.paths.join(result.root, platform === 'win32' ? 'WPILibManager.exe'
        : platform === 'darwin' ? 'WPILib Manager.app/Contents/MacOS/wpilib-manager' : 'wpilib-manager'));
      assert.equal(JSON.stringify(call.args), JSON.stringify(['--command', 'launch-' + names[i], '--root', result.root]));
      assert(!call.config.shell);assert(call.config.timeout && call.config.maxBuffer);
    }
  }
  for (const options of [{invalid:true}, {oversized:true}]) {
    const result = await fixture('linux', options);
    assert.equal(result.registered.length, 0);assert.equal(result.calls.length, 0);
    assert(!result.warnings.join('').includes('private-invalid-input'));
  }
  for (const options of [{failure:true}, {badResponse:true}]) {
    const result = await fixture('linux', options);assert(!await result.registered[0].runTool());
  }
  assert.equal((await fixture('linux', {names:['glass','../unrelated']})).registered.length, 1);
  console.log('Passed managed editor tool discovery and shell-free launch contracts');
})().catch(error => {console.error(error);process.exitCode=1;});

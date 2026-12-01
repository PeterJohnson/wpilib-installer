// Adapter for the pinned alpha-8 extension and the retained WPILib manager.
// Package-owned files remain immutable; tool settings belong to the manager's
// per-user profiles. Use execFile so spaces and shell metacharacters stay data.
'use strict';
const upstream = require('./out/extension.js');
const fs = require('fs').promises;
const path = require('path');
const childProcess = require('child_process');
const tools = [
  ['glass', 'Glass'], ['outlineviewer', 'OutlineViewer'], ['sysid', 'SysId'],
  ['datalogtool', 'Data Log Tool'], ['wpical', 'WPIcal'],
  ['elastic', 'Elastic'], ['advantagescope', 'AdvantageScope']
];
exports.activate = async context => {
  const api = await upstream.activate(context);
  const root = api.getUtilitiesAPI().getWPILibHomeDir();
  const statePath = path.join(root, '.wpilib-manager.json');
  let packages;
  try {
    const info = await fs.stat(statePath);
    if (!info.isFile() || info.size > 64 * 1024 * 1024) throw new Error('Invalid manager inventory');
    packages = JSON.parse(await fs.readFile(statePath, 'utf8')).packages;
    if (!packages || typeof packages !== 'object' || Array.isArray(packages))
      throw new Error('Invalid manager inventory');
  } catch (error) {
    // This adapter can also be inspected outside a managed installation. Never
    // turn an unreadable inventory into guessed executables or shell commands.
    console.warn('WPILib managed tool discovery is unavailable. Open the manager to verify the installation.');
    return api;
  }
  const manager = path.join(root, process.platform === 'win32' ? 'WPILibManager.exe'
    : process.platform === 'darwin' ? 'WPILib Manager.app/Contents/MacOS/wpilib-manager' : 'wpilib-manager');
  for (const [name, title] of tools) {
    if (!Object.prototype.hasOwnProperty.call(packages, 'org.wpilib.' + name)) continue;
    api.getToolAPI().addTool({
      getDisplayName: () => title,
      getDescription: () => 'Installed WPILib tool',
      runTool: () => new Promise(resolve => {
        childProcess.execFile(manager, ['--command', 'launch-' + name, '--root', root],
          {timeout: 120000, maxBuffer: 1024 * 1024, windowsHide: true}, (error, stdout) => {
            if (error) return resolve(false);
            try { resolve(JSON.parse(stdout).status === 'ok'); }
            catch { resolve(false); }
          });
      })
    });
  }
  return api;
};
exports.deactivate = () => upstream.deactivate?.();

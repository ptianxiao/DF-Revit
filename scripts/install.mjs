// Builds the add-in and installs it for this Windows user: the same steps as install.ps1, for machines
// whose policy allows only signed PowerShell scripts. Node 18 or later, no dependencies.
//
//   node scripts/install.mjs
//
// It uses the dotnet given by DOTNET_ROOT, else %USERPROFILE%\dotnet (an SDK unzipped there needs no
// installer), else dotnet on the PATH. Close Revit before reinstalling, since it holds the DLLs open.
import { spawnSync } from 'node:child_process';
import { copyFileSync, existsSync, mkdirSync, readdirSync } from 'node:fs';
import { homedir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

function fail(message) {
  console.error(message);
  process.exit(1);
}

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const addins = join(process.env.APPDATA, 'Autodesk', 'Revit', 'Addins', '2026');
const target = join(addins, 'DFRevit');

const candidates = [process.env.DOTNET_ROOT, join(homedir(), 'dotnet')]
  .filter(Boolean)
  .map((dir) => join(dir, 'dotnet.exe'));
const dotnet = candidates.find((exe) => existsSync(exe)) ?? 'dotnet';

const build = spawnSync(dotnet, ['build', join(root, 'src', 'DFRevit.Addin'), '-c', 'Release'], {
  stdio: 'inherit',
  env: { ...process.env, DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_NOLOGO: '1' },
});
if (build.error) fail(`Could not run ${dotnet}: ${build.error.message}`);
if (build.status !== 0) fail('The build failed.');

const output = join(root, 'src', 'DFRevit.Addin', 'bin', 'Release', 'net10.0-windows');
mkdirSync(target, { recursive: true });
try {
  for (const name of readdirSync(output).filter((n) => n.startsWith('DFRevit.') || n.startsWith('Microsoft.CodeAnalysis'))) {
    copyFileSync(join(output, name), join(target, name));
  }
} catch (e) {
  if (e.code === 'EBUSY' || e.code === 'EPERM') fail('Revit holds the add-in open: close Revit and run this again.');
  throw e;
}
copyFileSync(join(root, 'src', 'DFRevit.Addin', 'DFRevit.addin'), join(addins, 'DFRevit.addin'));
console.log(`Installed to ${target}.`);

import 'dotenv/config';
try {
  const { buildProject } = await import('./build.js');
  await buildProject();
  const { startBackend } = await import('./backend.js');
  await startBackend({ frontend: true });
} catch (error) {
  console.error(error.message);
  process.exitCode = 1;
}

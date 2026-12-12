import { realpathSync } from "node:fs";
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";

import { loadConfig } from "./config.ts";
import { redactSecrets } from "./errors.ts";
import { startGeekVideoHttpServer, type StartedGeekVideoHttpServer } from "./http-server.ts";
import { SERVER_NAME } from "./mcp-server.ts";

export async function runMain(env: NodeJS.ProcessEnv = process.env): Promise<StartedGeekVideoHttpServer> {
  const config = loadConfig(env);
  const started = await startGeekVideoHttpServer({
    config,
    host: "0.0.0.0",
    port: config.port,
    log: (line) => console.log(JSON.stringify(line)),
  });

  console.log(
    JSON.stringify({
      event: "listening",
      service: SERVER_NAME,
      host: started.host,
      port: started.port,
      geekApiUrl: config.geekApiUrl,
    }),
  );

  return started;
}

function isExecutedDirectly(): boolean {
  const entry = process.argv[1];
  if (!entry) {
    return false;
  }
  const modulePath = fileURLToPath(import.meta.url);
  try {
    return realpathSync(entry) === realpathSync(modulePath);
  } catch {
    return resolve(entry) === resolve(modulePath);
  }
}

if (isExecutedDirectly()) {
  runMain()
    .then((started) => {
      let shuttingDown = false;
      const shutdown = (signal: NodeJS.Signals): void => {
        if (shuttingDown) {
          return;
        }
        shuttingDown = true;
        console.log(JSON.stringify({ event: "shutdown", service: SERVER_NAME, signal }));
        started
          .close()
          .then(() => {
            process.exit(0);
          })
          .catch((err: unknown) => {
            const msg = err instanceof Error ? err.message : String(err);
            console.error(
              JSON.stringify({
                event: "shutdown_error",
                service: SERVER_NAME,
                error: redactSecrets(msg, [process.env["GEEK_VIDEO_JWT"]]),
              }),
            );
            process.exit(1);
          });
      };

      process.once("SIGINT", () => shutdown("SIGINT"));
      process.once("SIGTERM", () => shutdown("SIGTERM"));
    })
    .catch((err: unknown) => {
      const msg = err instanceof Error ? err.message : String(err);
      console.error(
        JSON.stringify({
          event: "startup_error",
          service: SERVER_NAME,
          error: redactSecrets(msg, [process.env["GEEK_VIDEO_JWT"]]),
        }),
      );
      process.exit(1);
    });
}

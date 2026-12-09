import { createServer as createHttpsServer, type Server } from 'node:https';
import { readFileSync } from 'node:fs';
import type { AddressInfo } from 'node:net';

/**
 * A minimal GitHub Enterprise Server REST stand-in for the e2e run (plan X.17c, task 5): just the calls that binding a solution and
 * starting a Git edit session make through src/Xrmd.Admin/Git/Hosts/GitHubClient.cs: `GET branches/{b}` (protected), `GET git/ref/heads/{b}`,
 * `POST git/refs` and `GET {repo}`. Any other call answers 404, so a session that needs more fails visibly. It serves https with the run's
 * throwaway certificate, which the host trusts through SSL_CERT_FILE (see global-setup). `https://localhost:{port}/e2e/repo` is the remote;
 * the host kind is `github` (given with `--host`), the API base `https://localhost:{port}/api/v3/`.
 */
export interface GitHostStub {
  /** The remote URL to bind to, e.g. `https://localhost:4433/e2e/repo`. */
  remote: string;
  close(): Promise<void>;
}

const HEAD = '1111111111111111111111111111111111111111';

export async function startGitHostStub(certPath: string, keyPath: string): Promise<{ stub: GitHostStub; server: Server }> {
  const branches = new Map<string, string>([['main', HEAD]]);
  const prefix = '/api/v3/repos/e2e/repo';
  const server = createHttpsServer({ cert: readFileSync(certPath), key: readFileSync(keyPath) }, (req, res) => {
    const url = new URL(req.url ?? '/', 'https://localhost');
    const path = decodeURIComponent(url.pathname);
    const json = (status: number, body: unknown) => {
      res.writeHead(status, { 'content-type': 'application/json' });
      res.end(JSON.stringify(body));
    };
    const chunks: Buffer[] = [];
    req.on('data', (c: Buffer) => chunks.push(c));
    req.on('end', () => {
      if (path === prefix && req.method === 'GET') return json(200, { full_name: 'e2e/repo' });
      let m = /^\/api\/v3\/repos\/e2e\/repo\/branches\/(.+)$/.exec(path);
      if (m && req.method === 'GET') return branches.has(m[1]) ? json(200, { name: m[1], protected: true }) : json(404, { message: 'Branch not found' });
      m = /^\/api\/v3\/repos\/e2e\/repo\/git\/ref\/heads\/(.+)$/.exec(path);
      if (m && req.method === 'GET') {
        const sha = branches.get(m[1]);
        return sha ? json(200, { ref: `refs/heads/${m[1]}`, object: { sha, type: 'commit' } }) : json(404, { message: 'Not Found' });
      }
      if (path === `${prefix}/git/refs` && req.method === 'POST') {
        const body = JSON.parse(Buffer.concat(chunks).toString('utf8') || '{}') as { ref?: string; sha?: string };
        const name = body.ref?.replace(/^refs\/heads\//, '');
        if (!name || !body.sha) return json(422, { message: 'Invalid' });
        if (branches.has(name)) return json(422, { message: 'Reference already exists' });
        branches.set(name, body.sha);
        return json(201, { ref: body.ref, object: { sha: body.sha } });
      }
      return json(404, { message: `Not stubbed: ${req.method} ${path}` });
    });
  });
  await new Promise<void>((ok) => server.listen(0, '127.0.0.1', ok));
  server.unref();
  const port = (server.address() as AddressInfo).port;
  return {
    server,
    stub: {
      remote: `https://localhost:${port}/e2e/repo`,
      close: () => new Promise<void>((ok) => server.close(() => ok())),
    },
  };
}

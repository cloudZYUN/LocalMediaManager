export interface ScraperComposeTemplateOptions {
  amanePort?: number
  metaTubePort?: number
  javinizerPort?: number
  proxyUrl?: string
  dataDir?: string
}

function normalizePort(value: number | undefined, fallback: number): number {
  if (typeof value !== 'number' || !Number.isInteger(value) || value < 1 || value > 65535) {
    return fallback
  }
  return value
}

function normalizeProxy(value: string | undefined): string {
  const trimmed = (value ?? '').trim()
  if (!trimmed) return ''
  try {
    const parsed = new URL(trimmed)
    return parsed.protocol === 'http:' || parsed.protocol === 'https:' ? trimmed : ''
  } catch {
    return ''
  }
}

export function buildScraperComposeYaml(options: ScraperComposeTemplateOptions = {}): string {
  const amanePort = normalizePort(options.amanePort, 18086)
  const metaTubePort = normalizePort(options.metaTubePort, 8080)
  const javinizerPort = normalizePort(options.javinizerPort, 8765)
  const proxy = normalizeProxy(options.proxyUrl)
  const dataDir = (options.dataDir ?? './scraper-data').trim().replace(/[\\/]+$/, '') || './scraper-data'
  // YAML double-quoted scalar; JSON escaping keeps Windows backslashes,
  // Chinese characters, spaces and colons safe.
  const yamlQuote = (value: string) => JSON.stringify(value)

  const javinizerOrigins = Array.from(
    new Set([
      'http://localhost:8765',
      'http://127.0.0.1:8765',
      `http://localhost:${javinizerPort}`,
      `http://127.0.0.1:${javinizerPort}`,
      `http://host.docker.internal:${javinizerPort}`,
    ]),
  ).join(',')

  const proxyLines = proxy
    ? [
        `      HTTP_PROXY: "${proxy}"`,
        `      HTTPS_PROXY: "${proxy}"`,
        `      ALL_PROXY: "${proxy}"`,
        `      http_proxy: "${proxy}"`,
        `      https_proxy: "${proxy}"`,
        `      NO_PROXY: "localhost,127.0.0.1,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,host.docker.internal"`,
        `      no_proxy: "localhost,127.0.0.1,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,host.docker.internal"`,
      ]
    : []

  return [
    'name: lmm-scraper',
    '',
    'services:',
    '  amane:',
    '    image: ghcr.io/sqzw-x/amane:latest',
    '    container_name: lmm-amane',
    '    restart: unless-stopped',
    '    labels:',
    '      lmm.managed: "true"',
    '    ports:',
    `      - "${amanePort}:8000"`,
    '    environment:',
    '      AMANE_DATA_DIR: /data',
    '      AMANE_LOG_DIR: /data/logs',
    ...proxyLines,
    '      TZ: Asia/Shanghai',
    '    extra_hosts:',
    '      - "host.docker.internal:host-gateway"',
    '    volumes:',
    `      - ${yamlQuote(`${dataDir}/amane-data:/data`)}`,
    '    healthcheck:',
    '      test: ["CMD", "python", "-c", "import urllib.request; urllib.request.urlopen(\'http://127.0.0.1:8000/api/health\', timeout=3)"]',
    '      interval: 15s',
    '      timeout: 5s',
    '      retries: 6',
    '      start_period: 20s',
    '',
    '  metatube:',
    '    image: ghcr.io/metatube-community/metatube-server:latest',
    '    container_name: lmm-metatube',
    '    restart: unless-stopped',
    '    labels:',
    '      lmm.managed: "true"',
    '    command: ["-dsn", "/config/metatube.db", "-db-auto-migrate"]',
    '    ports:',
    `      - "${metaTubePort}:8080"`,
    '    environment:',
    '      PORT: "8080"',
    ...proxyLines,
    '      TZ: Asia/Shanghai',
    '    extra_hosts:',
    '      - "host.docker.internal:host-gateway"',
    '    volumes:',
    `      - ${yamlQuote(`${dataDir}/metatube-data:/config`)}`,
    '    healthcheck:',
    '      test: ["CMD-SHELL", "wget -qO- http://127.0.0.1:8080/ >/dev/null || exit 1"]',
    '      interval: 15s',
    '      timeout: 5s',
    '      retries: 6',
    '      start_period: 20s',
    '',
    '  javinizer:',
    '    image: ghcr.io/javinizer/javinizer-go:latest',
    '    container_name: lmm-javinizer',
    '    restart: unless-stopped',
    '    labels:',
    '      lmm.managed: "true"',
    '    ports:',
    `      - "${javinizerPort}:8765"`,
    '    environment:',
    '      JAVINIZER_HOME: /javinizer',
    '      JAVINIZER_CONFIG: /javinizer/config.yaml',
    '      JAVINIZER_DB: /javinizer/javinizer.db',
    '      JAVINIZER_LOG_DIR: /javinizer/logs',
    '      JAVINIZER_TEMP_DIR: /javinizer/temp',
    '      JAVINIZER_SETUP_TRUSTED_CIDRS: "127.0.0.0/8,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,::1/128,fc00::/7,fe80::/10"',
    `      JAVINIZER_INIT_ALLOWED_ORIGINS: "${javinizerOrigins}"`,
    ...proxyLines,
    '      TZ: Asia/Shanghai',
    '    extra_hosts:',
    '      - "host.docker.internal:host-gateway"',
    '    volumes:',
    `      - ${yamlQuote(`${dataDir}/javinizer-data:/javinizer`)}`,
    '    healthcheck:',
    '      test: ["CMD-SHELL", "wget -qO- http://127.0.0.1:8765/health >/dev/null || exit 1"]',
    '      interval: 15s',
    '      timeout: 5s',
    '      retries: 10',
    '      start_period: 60s',
    '',
  ].join('\n')
}

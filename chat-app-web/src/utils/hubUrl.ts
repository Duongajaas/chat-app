export function resolveHubUrl(apiBase: string, override?: string): string {
  if (override?.trim()) return override.trim();
  const backendBase = apiBase.trim().replace(/\/+$/, "").replace(/\/api$/i, "");
  return `${backendBase}/hubs/chat`;
}

import { useEffect, useState } from "react";
import { BASE_URL } from "../api/client";
import { resolveAvatarUrl } from "../utils/avatars";
interface AvatarProps {
  src?: string | null;
  name: string;
  color?: string;
  size?: number;
  isOnline?: boolean;
}

function getInitials(name: string): string {
  const parts = name.trim().split(/\s+/);
  if (parts.length === 1) return parts[0].slice(0, 2).toUpperCase();
  return (parts[0][0] + parts[parts.length - 1][0]).toUpperCase();
}

export function Avatar({ name, color = "#33d6a6", size = 40, isOnline, src }: AvatarProps) {
  const [failed, setFailed] = useState(false);
  useEffect(() => setFailed(false), [src]);
  return (
    <div className="avatar-wrap" style={{ width: size, height: size }}>
      <div className="avatar-circle" style={{ width: size, height: size, background: color, fontSize: size * 0.38 }}>
        {src && !failed ? <img src={resolveAvatarUrl(src, BASE_URL)} alt={name} onError={() => setFailed(true)} style={{ width: "100%", height: "100%", objectFit: "cover", borderRadius: "50%" }} /> : getInitials(name)}
      </div>
      {isOnline && <span className="avatar-online-dot" />}
    </div>
  );
}

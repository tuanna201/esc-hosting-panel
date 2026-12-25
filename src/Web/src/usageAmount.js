export function usageAmount(bytes, measuredUtc) {
 if (!measuredUtc || bytes == null) return '—';
 return bytes < 1048576 ? bytes + ' B' : (bytes / 1048576).toFixed(1) + ' MB';
}

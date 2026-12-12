/** The two small pictures of a row's buttons (download, go to the message); decoration, the button names them. */
export function RowIcon({ name }: { name: 'download' | 'jump' }) {
  return (
    <svg
      width="16"
      height="16"
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth="2"
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      {name === 'download' ? <path d="M12 4v11M7 11l5 5 5-5M5 20h14" /> : <path d="M5 12h14M13 6l6 6-6 6" />}
    </svg>
  );
}

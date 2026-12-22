/** The text colours the editor offers. They are written into the content, which is read on a white page: no theme tokens. */
export const TEXT_COLORS = [
  ['richtext.color.black', '#000000'],
  ['richtext.color.gray', '#666666'],
  ['richtext.color.red', '#c00000'],
  ['richtext.color.orange', '#c55a11'],
  ['richtext.color.green', '#00703c'],
  ['richtext.color.blue', '#0050b0'],
  ['richtext.color.purple', '#7030a0'],
] as const;

/** The page a message is read and edited on: messages are written for a white page, whatever the theme. */
export const PAGE_BACKGROUND = 'white';
export const PAGE_TEXT = 'black';

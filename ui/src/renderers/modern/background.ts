import { tokens } from '@fluentui/react-components';
import { sectionColor, sectionStyle, type BackgroundColor, type BackgroundName, type FormBackground } from '../../parsers/presentationJson';
import type { FormBackgrounds, SectionPaint } from '../classic/form/controlEnv';

/** The Fluent palette token of each named colour: a soft tint in the light theme, a deep shade in the dark one. */
export const BACKGROUND_TOKENS: Record<BackgroundName, string> = {
  yellow: tokens.colorPaletteYellowBackground2,
  orange: tokens.colorPalettePeachBackground2,
  red: tokens.colorPaletteRedBackground2,
  pink: tokens.colorPalettePinkBackground2,
  purple: tokens.colorPaletteLavenderBackground2,
  blue: tokens.colorPaletteBlueBackground2,
  teal: tokens.colorPaletteLightTealBackground2,
  green: tokens.colorPaletteGreenBackground2,
  gray: tokens.colorPalettePlatinumBackground2,
};

/**
 * The strong shade of each named colour for a card section: its accent bar and its title. Both follow the theme, and the
 * title shade reads on the normal surface in light and dark.
 */
export const ACCENT_TOKENS: Record<BackgroundName, { bar: string; title: string }> = {
  yellow: { bar: tokens.colorPaletteYellowBorderActive, title: tokens.colorPaletteYellowForeground2 },
  orange: { bar: tokens.colorPalettePeachBorderActive, title: tokens.colorPalettePeachForeground2 },
  red: { bar: tokens.colorPaletteRedBorderActive, title: tokens.colorPaletteRedForeground2 },
  pink: { bar: tokens.colorPalettePinkBorderActive, title: tokens.colorPalettePinkForeground2 },
  purple: { bar: tokens.colorPaletteLavenderBorderActive, title: tokens.colorPaletteLavenderForeground2 },
  blue: { bar: tokens.colorPaletteBlueBorderActive, title: tokens.colorPaletteBlueForeground2 },
  teal: { bar: tokens.colorPaletteLightTealBorderActive, title: tokens.colorPaletteLightTealForeground2 },
  green: { bar: tokens.colorPaletteGreenBorderActive, title: tokens.colorPaletteGreenForeground2 },
  gray: { bar: tokens.colorPalettePlatinumBorderActive, title: tokens.colorPalettePlatinumForeground2 },
};

/** How a section draws a stored colour in a style: a free colour is the bar and the title as it is. */
export function sectionPaint(colour: BackgroundColor, style: 'fill' | 'card'): SectionPaint {
  if (style === 'fill') return { style, background: backgroundCss(colour) };
  const accent = colour.startsWith('#') ? { bar: colour, title: colour } : ACCENT_TOKENS[colour as BackgroundName];
  return { style, ...accent };
}

/** The CSS value of a stored colour: the token of a name, a free colour as it is. */
export const backgroundCss = (colour: BackgroundColor): string => (colour.startsWith('#') ? colour : BACKGROUND_TOKENS[colour as BackgroundName]);

/** What the form's sections and field cells read: the CSS background of a section (by name) and of a field cell (by column). */
export function formBackgrounds(background: FormBackground | undefined): FormBackgrounds | undefined {
  if (!background) return undefined;
  const { sections, fields } = background;
  if (Object.keys(sections).length === 0 && Object.keys(fields).length === 0) return undefined;
  return {
    section: (name) => (Object.hasOwn(sections, name) ? sectionPaint(sectionColor(sections[name]), sectionStyle(sections[name])) : undefined),
    field: (attribute) => {
      const key = attribute.toLowerCase();
      return Object.hasOwn(fields, key) ? backgroundCss(fields[key]) : undefined;
    },
  };
}

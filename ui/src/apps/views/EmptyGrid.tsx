import { Button, makeStyles, Subtitle2, Text, tokens } from '@fluentui/react-components';
import { t } from '../../shell/i18n/t';
import { NewIcon } from '../../shell/icons';

const useStyles = makeStyles({
  // Fills what the grid's card leaves under the column headers, and centres its content both ways.
  root: {
    flex: '1 1 auto',
    display: 'flex',
    flexDirection: 'column',
    alignItems: 'center',
    justifyContent: 'center',
    gap: tokens.spacingVerticalS,
    padding: tokens.spacingVerticalXXL,
    textAlign: 'center',
  },
  art: { width: '220px', maxWidth: '60%', height: 'auto', marginBottom: tokens.spacingVerticalS },
  hint: { color: tokens.colorNeutralForeground3, maxWidth: '420px', textAlign: 'center' },
  action: { marginTop: tokens.spacingVerticalS },
});

/**
 * What the list's grid shows when the view answers no record: a cat in an empty box, "No records to show" and, when the
 * user may create records of the table, a New button.
 */
export function EmptyGrid({ onNew }: { onNew?: () => void }) {
  const styles = useStyles();
  return (
    <div className={styles.root} data-empty-grid="">
      <EmptyBoxCat className={styles.art} />
      <Subtitle2 as="h3" style={{ margin: 0 }}>
        {t('apps.views.emptyTitle')}
      </Subtitle2>
      <Text className={styles.hint}>{t(onNew ? 'apps.views.emptyHintNew' : 'apps.views.emptyHint')}</Text>
      {onNew && (
        <Button className={styles.action} appearance="primary" icon={<NewIcon />} onClick={onNew}>
          {t('apps.views.new')}
        </Button>
      )}
    </div>
  );
}

// The illustration: a Maine Coon (tufted ears, ruff, striped tail) sitting in an open cardboard box, its paws on the rim.
// Drawn for xrmverse (Apache 2.0, no third-party art). The fur and the box keep their colours in every theme; the parts
// that stand on the page's background (ear tufts, floor shadow) follow the theme's tokens, so they show in the dark theme.
const FUR = '#b8783a';
const STRIPE = '#6b3f1c';
const CREAM = '#f6e6cf';
const INK = '#3a2616';
const PINK = '#e79a9a';
const EYE = '#9cc94a';
const BOX = '#d9a066';
const BOX_SHADE = '#bd8245';
const BOX_INSIDE = '#7a4b22';
const FLAP = '#e6b57d';
const TAPE = '#f0d3a3';
const TAIL = 'M196,134 C236,124 244,84 226,58 C218,46 206,50 210,60';

function Paw({ x, y, r }: { x: number; y: number; r: number }) {
  return (
    <g transform={`translate(${x} ${y}) rotate(${r})`}>
      <ellipse rx="15" ry="11" fill={CREAM} stroke={INK} strokeWidth="2" />
      <path d="M-6,-2 L-6,6 M1,-3 L1,7 M7,-1 L7,6" stroke={INK} strokeWidth="1.4" strokeLinecap="round" />
    </g>
  );
}

function EmptyBoxCat({ className }: { className?: string }) {
  const outline = { stroke: INK, strokeWidth: 2, strokeLinejoin: 'round' as const };
  return (
    <svg className={className} viewBox="0 0 260 230" role="presentation" aria-hidden="true" focusable="false">
      <ellipse cx="130" cy="214" rx="100" ry="9" fill={tokens.colorNeutralStroke2} />
      {/* The box's back flaps and its dark inside. */}
      <path d="M58,132 L74,112 L46,96 L28,120 Z" fill={FLAP} {...outline} />
      <path d="M202,132 L186,112 L214,96 L232,120 Z" fill={FLAP} {...outline} />
      <path d="M58,132 L74,112 L186,112 L202,132 Z" fill={BOX_INSIDE} {...outline} />
      {/* The striped tail over the box's side. */}
      <path d={TAIL} stroke={INK} strokeWidth="22" fill="none" strokeLinecap="round" />
      <path d={TAIL} stroke={FUR} strokeWidth="18" fill="none" strokeLinecap="round" />
      <path d={TAIL} stroke={STRIPE} strokeWidth="18" fill="none" strokeDasharray="5 11" />
      <ellipse cx="130" cy="128" rx="44" ry="22" fill={FUR} stroke={INK} strokeWidth="2" />
      <g transform="translate(130 92)">
        {/* Ruff, ears with their lynx tufts, head with cheek fur. */}
        <path
          d="M-50,-4 L-58,8 L-48,12 L-54,24 L-40,24 L-40,36 L-26,32 L-18,44 L-6,36 L0,46 L6,36 L18,44 L26,32 L40,36 L40,24 L54,24 L48,12 L58,8 L50,-4 Z"
          fill={CREAM}
          {...outline}
        />
        <path d="M-40,-22 L-46,-66 L-10,-40 Z" fill={FUR} {...outline} />
        <path d="M40,-22 L46,-66 L10,-40 Z" fill={FUR} {...outline} />
        <path d="M-36,-28 L-41,-56 L-18,-39 Z" fill={PINK} />
        <path d="M36,-28 L41,-56 L18,-39 Z" fill={PINK} />
        <path
          d="M-46,-66 L-49,-80 M-46,-66 L-43,-79 M-46,-66 L-53,-75 M46,-66 L49,-80 M46,-66 L43,-79 M46,-66 L53,-75"
          stroke={tokens.colorNeutralForeground2}
          strokeWidth="2"
          strokeLinecap="round"
        />
        <path
          d="M-44,-14 C-46,-40 -24,-46 0,-46 C24,-46 46,-40 44,-14 L52,-4 L44,0 L50,10 L38,10 L40,20 L24,18 C14,26 -14,26 -24,18 L-40,20 L-38,10 L-50,10 L-44,0 L-52,-4 Z"
          fill={FUR}
          {...outline}
        />
        <path
          d="M0,-44 L0,-30 M-9,-43 L-6,-30 M9,-43 L6,-30 M-30,-30 L-22,-26 M30,-30 L22,-26 M-44,-8 L-34,-6 M44,-8 L34,-6"
          stroke={STRIPE}
          strokeWidth="3"
          strokeLinecap="round"
        />
        {/* Eyes, muzzle, nose, mouth and whiskers. */}
        <ellipse cx="-17" cy="-14" rx="9" ry="8" fill={EYE} stroke={INK} strokeWidth="2" />
        <ellipse cx="17" cy="-14" rx="9" ry="8" fill={EYE} stroke={INK} strokeWidth="2" />
        <ellipse cx="-17" cy="-14" rx="2.6" ry="6" fill={INK} />
        <ellipse cx="17" cy="-14" rx="2.6" ry="6" fill={INK} />
        <circle cx="-14" cy="-17" r="1.8" fill="#fff" />
        <circle cx="20" cy="-17" r="1.8" fill="#fff" />
        <ellipse cx="-8" cy="9" rx="10" ry="8" fill={CREAM} />
        <ellipse cx="8" cy="9" rx="10" ry="8" fill={CREAM} />
        <path d="M-5,2 L5,2 L0,8 Z" fill={PINK} stroke={INK} strokeWidth="1.5" strokeLinejoin="round" />
        <path d="M0,8 L0,12 M-6,14 C-3,17 0,15 0,12 C0,15 3,17 6,14" stroke={INK} strokeWidth="1.6" fill="none" strokeLinecap="round" />
        <path d="M-14,8 L-40,4 M-14,11 L-40,13 M14,8 L40,4 M14,11 L40,13" stroke={INK} strokeWidth="1" opacity="0.55" />
      </g>
      {/* The box's front, its shaded rim and the tape. */}
      <path d="M58,132 L202,132 L196,206 L64,206 Z" fill={BOX} {...outline} />
      <path d="M58,132 L202,132 L200,146 L60,146 Z" fill={BOX_SHADE} opacity="0.55" />
      <path d="M118,150 L142,150 L140,206 L120,206 Z" fill={TAPE} opacity="0.7" />
      <Paw x={108} y={134} r={-8} />
      <Paw x={152} y={134} r={8} />
    </svg>
  );
}

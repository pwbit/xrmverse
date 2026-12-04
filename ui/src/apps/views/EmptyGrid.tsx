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
  hint: { color: tokens.colorNeutralForeground3, maxWidth: '420px', textAlign: 'center' },
  action: { marginTop: tokens.spacingVerticalS },
});

/**
 * What the list's grid shows when the view answers no record: "No records to show", a hint and, when the user may create
 * records of the table, a New button.
 */
export function EmptyGrid({ onNew }: { onNew?: () => void }) {
  const styles = useStyles();
  return (
    <div className={styles.root} data-empty-grid="">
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

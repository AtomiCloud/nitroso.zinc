import { Text, Heading } from '@react-email/components';
import { EmailLayout } from './lib/layout';

interface TrainsCancelledAdminEmailProps {
  baseUrl: string;
  userEmail: string;
  whatsappUrl: string;
  telegramUrl: string;
  supportEmail: string;
  trains: string;
  summary: string;
  told: string;
  rows: string;
}

const head = ['Date', 'Train', 'Direction', 'Bookings cancelled', 'Given back'];

// staff only: sums per train, no people
export const TrainsCancelledAdminEmail = ({
  baseUrl = '{{ baseUrl }}',
  userEmail = '{{ userEmail }}',
  whatsappUrl = '{{ whatsappUrl }}',
  telegramUrl = '{{ telegramUrl }}',
  supportEmail = '{{ supportEmail }}',
  trains = '{{ trains }}',
  summary = '{{ summary }}',
  told = '{{ told }}',
  rows = '{{{ rows }}}',
}: TrainsCancelledAdminEmailProps) => {
  const title = `KTMB cancelled ${trains}`;

  return (
    <EmailLayout
      baseUrl={baseUrl}
      supportEmail={supportEmail}
      whatsappUrl={whatsappUrl}
      telegramUrl={telegramUrl}
      subject={title}
      previewText={summary}
      userEmail={userEmail}
      showTrustBanner={false}
    >
      <Heading
        as="h1"
        style={{ fontSize: '28px', fontWeight: 'bold', color: '#111827', margin: '0 0 24px 0', lineHeight: '1.2' }}
      >
        {title}.
      </Heading>
      <Text style={message}>{summary}</Text>
      <table width="100%" cellPadding={0} cellSpacing={0} style={{ borderCollapse: 'collapse', margin: '0 0 25px 0' }}>
        <thead>
          <tr>
            {head.map((h) => (
              <th key={h} align="left" style={{ padding: '8px', borderBottom: '2px solid #d1d5db', fontSize: '12px', color: '#6b7280' }}>
                {h}
              </th>
            ))}
          </tr>
        </thead>
        <tbody dangerouslySetInnerHTML={{ __html: rows }} />
      </table>
      <Text style={message}>{told}</Text>
    </EmailLayout>
  );
};

TrainsCancelledAdminEmail.PreviewProps = {
  baseUrl: 'https://bunnybooker.com',
  telegramUrl: 'https://t.me/bunnybooker',
  whatsappUrl: 'https://wa.me/60123456789',
  supportEmail: 'support@bunnybooker.com',
  userEmail: 'all admins and owners',
  trains: '1 train',
  summary: '3 bookings were cancelled. SGD 45.00 went back to the customers\' wallets.',
  told: 'The customers were told by e-mail.',
  rows: '<tr><td>Wed, Jan 20 2027</td><td>08:30</td><td>Johor Bahru → Singapore</td><td>3</td><td>SGD 45.00</td></tr>',
} as TrainsCancelledAdminEmailProps;

export default TrainsCancelledAdminEmail;

const message = { fontSize: '16px', lineHeight: '1.6', color: '#555555', margin: '0 0 25px 0' };

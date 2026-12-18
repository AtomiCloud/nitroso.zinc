import { Heading, Text } from '@react-email/components';
import { EmailLayout } from './lib/layout';
import { CallToAction } from './lib/call-to-action';

// One-off cut-over notice, sent by the upgrade cancel tool.
export default function WithdrawalCancelledUpgrade({
  baseUrl = '{{ baseUrl }}',
  userName = '{{ userName }}',
  userEmail = '{{ userEmail }}',
  supportEmail = '{{ supportEmail }}',
  whatsappUrl = '{{ whatsappUrl }}',
  telegramUrl = '{{ telegramUrl }}',
  amount = '{{ amount }}',
  withdrawalId = '{{ withdrawalId }}',
}) {
  return (
    <EmailLayout
      baseUrl={baseUrl}
      userEmail={userEmail}
      supportEmail={supportEmail}
      whatsappUrl={whatsappUrl}
      telegramUrl={telegramUrl}
      subject="Your withdrawal request was cancelled"
      previewText="We've upgraded withdrawals. Your request was cancelled and your money is back in your wallet."
    >
      <Heading>We've upgraded withdrawals, {userName}</Heading>
      <Text>
        Your withdrawal request of SGD {amount} was cancelled as part of the upgrade, and the money is back in your
        wallet.
      </Text>
      <Text>Please request your withdrawal again. You can now choose where each part of your money goes.</Text>
      <CallToAction href={`${baseUrl}/withdrawals`} text="Request a withdrawal" />
      <Text>Cancelled withdrawal ID: {withdrawalId}</Text>
    </EmailLayout>
  );
}

import { Heading, Text } from '@react-email/components';
import { EmailLayout } from './lib/layout';
import { CallToAction } from './lib/call-to-action';

export default function WithdrawalPayNowDetailsRequired({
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
      subject="Action needed: add your PayNow details"
      previewText="A card refund could not go through. Add your PayNow details so we can pay you."
    >
      <Heading>We need your PayNow details, {userName}</Heading>
      <Text>
        One of the card refunds for your withdrawal of SGD {amount} could not go through. Your money is safe and still
        reserved for you.
      </Text>
      <Text>
        To pay that part by PayNow instead, please add your PayNow full name (as registered) and mobile number in the
        app.
      </Text>
      <CallToAction href={`${baseUrl}/withdrawals/${withdrawalId}`} text="Add PayNow details" />
      <Text>Withdrawal ID: {withdrawalId}</Text>
    </EmailLayout>
  );
}

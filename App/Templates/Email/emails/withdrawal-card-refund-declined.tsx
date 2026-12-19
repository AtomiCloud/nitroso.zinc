import { Heading, Text } from '@react-email/components';
import { EmailLayout } from './lib/layout';
import { CallToAction } from './lib/call-to-action';

// Legacy flow: every refund of a card-refund withdrawal failed at Airwallex
// (wording stays neutral: FAILED / CANCELLED is not always the issuer). zinc returned the money to the wallet, and it can now be
// withdrawn by PayNow (it no longer goes back to that card).
export default function WithdrawalCardRefundDeclined({
  baseUrl = '{{ baseUrl }}',
  userName = '{{ userName }}',
  userEmail = '{{ userEmail }}',
  supportEmail = '{{ supportEmail }}',
  whatsappUrl = '{{ whatsappUrl }}',
  telegramUrl = '{{ telegramUrl }}',
  amount = '{{ amount }}',
  returnedAmount = '{{ returnedAmount }}',
  cardLabel = '{{ cardLabel }}',
  withdrawalId = '{{ withdrawalId }}',
}) {
  return (
    <EmailLayout
      baseUrl={baseUrl}
      userEmail={userEmail}
      supportEmail={supportEmail}
      whatsappUrl={whatsappUrl}
      telegramUrl={telegramUrl}
      subject="Your card refund could not be completed"
      previewText="The money is back in your wallet. You can withdraw it by PayNow."
    >
      <Heading>Your card refund could not be completed, {userName}</Heading>
      <Text>
        We tried to refund your withdrawal of SGD {amount} to your {cardLabel}, but the refund could not be
        completed. Your money is safe: SGD {returnedAmount} is back in your BunnyBooker wallet.
      </Text>
      <Text>
        This money can no longer go back to that card. To get it out, open Withdraw in the app and choose PayNow. You
        will need your PayNow full name (as registered) and mobile number.
      </Text>
      <CallToAction href={`${baseUrl}/withdrawals`} text="Withdraw by PayNow" />
      <Text>Withdrawal ID: {withdrawalId}</Text>
    </EmailLayout>
  );
}

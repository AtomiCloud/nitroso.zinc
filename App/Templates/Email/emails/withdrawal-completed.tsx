import { Heading, Text } from '@react-email/components';
import { EmailLayout } from './lib/layout';

export default function WithdrawalCompleted({
  baseUrl = '{{ baseUrl }}',
  userName = '{{ userName }}',
  userEmail = '{{ userEmail }}',
  supportEmail = '{{ supportEmail }}',
  whatsappUrl = '{{ whatsappUrl }}',
  telegramUrl = '{{ telegramUrl }}',
  amount = '{{ amount }}',
  fee = '{{ fee }}',
  net = '{{ net }}',
  payeeName = '{{ payeeName }}',
  payNowNumber = '{{ payNowNumber }}',
  reference = '{{ reference }}',
  remarks = '{{ remarks }}',
  date = '{{ date }}',
  withdrawalId = '{{ withdrawalId }}',
}) {
  return (
    <EmailLayout
      baseUrl={baseUrl}
      userEmail={userEmail}
      supportEmail={supportEmail}
      whatsappUrl={whatsappUrl}
      telegramUrl={telegramUrl}
      subject="Withdrawal completed"
      previewText="Your PayNow withdrawal has been paid. Your PDF receipt is attached."
    >
      <Heading>Your withdrawal is paid, {userName}</Heading>
      <Text>
        SGD {net} has been paid to {payeeName} via PayNow ({payNowNumber}).
      </Text>
      <Text>
        Withdrawal: SGD {amount}
        <br />
        Fee: SGD {fee}
        <br />
        <strong>Amount paid: SGD {net}</strong>
      </Text>
      <Text>
        Paid at: {date}
        <br />
        Reference: {reference}
        <br />
        Remarks: {remarks}
        <br />
        Withdrawal ID: {withdrawalId}
      </Text>
      <Text>Your payout receipt PDF is attached. Keep it for your records.</Text>
    </EmailLayout>
  );
}

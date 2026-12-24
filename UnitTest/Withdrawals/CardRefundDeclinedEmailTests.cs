using App.Modules.Withdrawals.Data;
using App.StartUp.Email;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Withdrawals;

public class CardRefundDeclinedTemplateFactAttribute : FactAttribute
{
  public CardRefundDeclinedTemplateFactAttribute()
  {
    if (typeof(EmailRenderer).Assembly.GetManifestResourceStream("App.Templates.Email.templates.withdrawal-card-refund-declined.html") == null)
      Skip = "Email templates are not exported (run `task n` in App/Templates/Email): withdrawal-card-refund-declined";
  }
}

// The legacy "your card issuer declined the refund" email renders the branded
// layout with the amounts, the card and the PayNow call to action.
public class CardRefundDeclinedEmailTests
{
  [CardRefundDeclinedTemplateFact]
  public async Task The_declined_email_says_the_money_is_back_and_can_be_withdrawn_by_PayNow()
  {
    var html = (await new EmailRenderer(NullLogger<EmailRenderer>.Instance).RenderEmail(
      WithdrawalEmailService.CardRefundDeclinedTemplate,
      new Dictionary<string, object?>
      {
        ["baseUrl"] = "https://bunnybooker.example", ["whatsappUrl"] = "https://wa.example", ["telegramUrl"] = "https://t.example",
        ["supportEmail"] = "help@example.invalid", ["userName"] = "jane", ["userEmail"] = "jane@example.invalid",
        ["withdrawalId"] = "00000000-0000-0000-0000-000000000001", ["amount"] = "4.00", ["returnedAmount"] = "4.00",
        ["cardLabel"] = "Visa •••• 4242",
      })).SuccessOrDefault()!;
    var text = System.Text.RegularExpressions.Regex.Replace(
      System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", " ")), @"\s+", " ");

    text.Should().Contain("the refund could not be completed")
      .And.Contain("SGD 4.00 is back in your BunnyBooker wallet")
      .And.Contain("Visa •••• 4242")
      .And.Contain("choose PayNow")
      .And.Contain("00000000-0000-0000-0000-000000000001");
    html.Should().Contain("https://bunnybooker.example/withdrawals\"");
    html.Should().NotContain("{{");
  }
}

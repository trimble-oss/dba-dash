using DBADash;
using DBADash.Alert;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.ComponentModel.DataAnnotations;
using System.Linq;

namespace DBADashConfig.Test
{
    [TestClass]
    public class NotificationChannelTest
    {
        // Test data constants
        private static readonly DateTime DefaultTriggerDate = new DateTime(2026, 2, 9, 14, 30, 45);
        private const string DefaultAlertName = "TEST_ALERT";
        private const string DefaultMessage = "Test alert message";
        private const string DefaultConnectionId = "TestServer";
        private const string DefaultInstanceDisplayName = "TestServer";
        private const string DefaultAlertType = "Test";

        private const string DefaultChannelName = "TestChannel";
        private const string DefaultToEmail = "to@example.com";
        private const string DefaultResolutionToEmail = "resolved@example.com";

        [TestMethod]
        public void TestTriggerDatePlaceholder()
        {
            // Arrange
            var testAlert = CreateTestAlert();
            var emailChannel = new EmailNotificationChannel
            {
                ChannelName = DefaultChannelName
            };

            var template = "Alert triggered at {TriggerDate} on {Instance}";

            // Act
            var result = emailChannel.ReplacePlaceholders(testAlert, template);

            // Assert
            Assert.AreEqual($"Alert triggered at {testAlert.TriggerDate.ToUtcDateTimeOffset().ToStandardString()} on {DefaultInstanceDisplayName}", result);
        }

        [TestMethod]
        public void TestTriggerDatePlaceholderWithTimeZone()
        {
            // Arrange
            var testAlert = CreateTestAlert();
            var emailChannel = new EmailNotificationChannel
            {
                ChannelName = DefaultChannelName
            };

            var template = "Alert triggered at {TriggerDate:America/New_York} on {Instance}";

            // Act
            var result = emailChannel.ReplacePlaceholders(testAlert, template);

            var convertedDate = TimeZoneInfo.ConvertTime(testAlert.TriggerDate.ToUtcDateTimeOffset(), TimeZoneInfo.FindSystemTimeZoneById("America/New_York"));
            // Assert
            Assert.AreEqual($"Alert triggered at {convertedDate.ToStandardString()} on {DefaultInstanceDisplayName}", result);
        }

        [TestMethod]
        public void TestTriggerDatePlaceholderCaseInsensitive()
        {
            // Arrange
            var testAlert = CreateTestAlert(priority: Alert.Priorities.Medium1, triggerDate: new DateTime(2026, 2, 9, 10, 15, 30), message: "Test message", connectionId: "Server1", instanceDisplayName: "Server1");
            var emailChannel = new EmailNotificationChannel
            {
                ChannelName = DefaultChannelName
            };

            // Test various case combinations
            var templates = new[]
            {
                "{triggerdate}",
                "{TRIGGERDATE}",
                "{TriggerDate}",
                "{TrIgGeRdAtE}"
            };
            var formattedDate = testAlert.TriggerDate.ToUtcDateTimeOffset().ToStandardString();
            // Act & Assert
            foreach (var template in templates)
            {
                var result = emailChannel.ReplacePlaceholders(testAlert, template);
                Assert.AreEqual(formattedDate, result, $"Failed for template: {template}");
            }
        }

        [TestMethod]
        public void TestAllPlaceholdersIncludingTriggerDate()
        {
            // Arrange
            var testAlert = CreateTestAlert(
                alertName: "CPU_HIGH",
                priority: Alert.Priorities.Critical,
                triggerDate: new DateTime(2026, 2, 9, 16, 45, 0),
                message: "CPU usage is 95%",
                connectionId: "PROD-SQL-01",
                instanceDisplayName: "Production SQL Server",
                alertType: "Performance");

            var emailChannel = new EmailNotificationChannel
            {
                ChannelName = "ProdAlerts"
            };

            var template = "{Emoji} {AlertKey} {Action} on {Instance} at {TriggerDate}\n{Text}";

            // Act
            var result = emailChannel.ReplacePlaceholders(testAlert, template);
            var formattedDate = testAlert.TriggerDate.ToUtcDateTimeOffset().ToStandardString();

            // Assert
            Assert.Contains(formattedDate, result, "Result should contain formatted trigger date");
            Assert.Contains("CPU_HIGH", result, "Result should contain alert key");
            Assert.Contains("Production SQL Server", result, "Result should contain instance name");
            Assert.Contains("CPU usage is 95%", result, "Result should contain message text");
        }

        [TestMethod]
        public void TestTriggerDateInPlaceholdersList()
        {
            // Arrange
            var emailChannel = new EmailNotificationChannel
            {
                ChannelName = "TestChannel"
            };

            // Act
            var placeholders = emailChannel.Placeholders;

            // Assert
            Assert.Contains("{TriggerDate}", placeholders, "Placeholders list should contain {TriggerDate}");
        }

        [TestMethod]
        public void TestPriorityBucketPlaceholder()
        {
            // Arrange
            var testAlert = CreateTestAlert(priority: Alert.Priorities.Critical);
            var emailChannel = new EmailNotificationChannel { ChannelName = DefaultChannelName };

            // Act
            var result = emailChannel.ReplacePlaceholders(testAlert, "Bucket: {PriorityBucket}");

            // Assert
            Assert.AreEqual("Bucket: CRITICAL", result);
        }

        [TestMethod]
        public void TestPriorityBucketAndPriorityPlaceholdersDoNotCollide()
        {
            // {PriorityBucket} must be replaced before {Priority} so it is not partially matched.
            var testAlert = CreateTestAlert(priority: Alert.Priorities.Medium1);
            var emailChannel = new EmailNotificationChannel { ChannelName = DefaultChannelName };

            var result = emailChannel.ReplacePlaceholders(testAlert, "{PriorityBucket}/{Priority}");

            Assert.AreEqual($"{testAlert.PriorityBucket}/{testAlert.Priority}", result);
        }

        [TestMethod]
        public void TestNowPlaceholderIsReplaced()
        {
            // Arrange
            var testAlert = CreateTestAlert();
            var emailChannel = new EmailNotificationChannel { ChannelName = DefaultChannelName };

            var before = DateTimeOffset.UtcNow;
            // Act
            var result = emailChannel.ReplacePlaceholders(testAlert, "{Now}");
            var after = DateTimeOffset.UtcNow;

            // Assert - placeholder is replaced with a standard-format timestamp within the call window.
            Assert.IsFalse(result.Contains("{Now}", StringComparison.OrdinalIgnoreCase), "{Now} should be replaced");
            Assert.IsTrue(result == before.ToStandardString() || result == after.ToStandardString(),
                $"Expected {{Now}} to render current UTC time between {before.ToStandardString()} and {after.ToStandardString()}, got {result}");
        }

        [TestMethod]
        public void TestNowPlaceholderWithTimeZone()
        {
            // Arrange
            var testAlert = CreateTestAlert();
            var emailChannel = new EmailNotificationChannel { ChannelName = DefaultChannelName };

            var timeZone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
            var before = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, timeZone);
            // Act
            var result = emailChannel.ReplacePlaceholders(testAlert, "{Now:America/New_York}");
            var after = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, timeZone);

            // Assert
            Assert.IsFalse(result.Contains("{Now", StringComparison.OrdinalIgnoreCase), "{Now:tz} should be replaced");
            Assert.IsTrue(result == before.ToStandardString() || result == after.ToStandardString(),
                $"Expected {{Now:America/New_York}} to render converted time, got {result}");
        }

        [TestMethod]
        public void TestNewPlaceholdersInPlaceholdersList()
        {
            var emailChannel = new EmailNotificationChannel { ChannelName = DefaultChannelName };

            var placeholders = emailChannel.Placeholders;

            Assert.Contains("{PriorityBucket}", placeholders, "Placeholders list should contain {PriorityBucket}");
            Assert.Contains("{Now}", placeholders, "Placeholders list should contain {Now}");
        }

        [TestMethod]
        public void GetEmailMessageTemplate_ReturnsHtmlTemplate()
        {
            // Ensure the HTML email template is accessible via the EmailNotificationChannel's default HTML property
            var emailChannel = new EmailNotificationChannel() { IsHTML = true };

            var content = emailChannel.GetEmailMessageTemplate();

            Assert.IsFalse(string.IsNullOrWhiteSpace(content), "Embedded HTML template should not be empty");
            StringAssert.Contains(content.ToLowerInvariant(), "<html", "Embedded resource should contain HTML content");
        }

        [TestMethod]
        public void GetEmailMessageTemplate_ReturnsPlainText()
        {
            // Ensure the plain-text email template is returned when IsHTML is false
            var emailChannel = new EmailNotificationChannel() { IsHTML = false };

            var content = emailChannel.GetEmailMessageTemplate();

            // When IsHTML is false ensure the returned template is not HTML
            Assert.IsFalse(string.IsNullOrWhiteSpace(content), "Template should not be empty");
            Assert.IsFalse(content.ToLowerInvariant().Contains("<html"), "Expected plain-text template, not HTML");
        }

        [TestMethod]
        public void TestCloudPlaceholders()
        {
            var testAlert = CreateTestAlert();
            testAlert.CloudProvider = "AWS";
            testAlert.CloudResourceID = "i-0123456789abcdef0";
            testAlert.CloudRegion = "eu-west-1";
            testAlert.CloudAccountID = "123456789012";
            var emailChannel = new EmailNotificationChannel { ChannelName = DefaultChannelName };

            var result = emailChannel.ReplacePlaceholders(testAlert, "{CloudProvider}|{CloudResourceID}|{CloudRegion}|{cloudaccountid}");

            Assert.AreEqual("AWS|i-0123456789abcdef0|eu-west-1|123456789012", result);
            foreach (var placeholder in new[] { "{CloudProvider}", "{CloudResourceID}", "{CloudRegion}", "{CloudAccountID}" })
            {
                Assert.Contains(placeholder, emailChannel.Placeholders, $"Placeholders list should contain {placeholder}");
            }
        }

        [TestMethod]
        public void TestCloudPlaceholdersEmptyWhenNoMetadata()
        {
            // JSON escaping must not render a missing value as "null"
            var webhookChannel = new WebhookNotificationChannel { ChannelName = DefaultChannelName };

            var result = webhookChannel.ReplacePlaceholders(CreateTestAlert(), "[{CloudProvider}{CloudResourceID}{CloudRegion}{CloudAccountID}]");

            Assert.AreEqual("[]", result);
        }

        [TestMethod]
        public void AWSDevOps_ResolvedEvent_TimestampDiffersFromCreated()
        {
            // The DevOps Agent de-duplicates on incidentId + timestamp, so a resolved event must not reuse the trigger time
            var channel = new AWSDevOpsNotificationChannel();
            var now = new DateTime(2026, 2, 9, 14, 35, 0);
            var alert = CreateTestAlert();

            var created = ParsePayload(channel.GetPayload(alert, now));

            alert.IsResolved = true;
            alert.NotificationCount = 1;
            alert.ResolvedDate = new DateTime(2026, 2, 9, 14, 31, 45);
            var resolved = ParsePayload(channel.GetPayload(alert, now));

            Assert.AreEqual("created", created["action"]?.ToString());
            Assert.AreEqual("resolved", resolved["action"]?.ToString());
            Assert.AreEqual(created["incidentId"]?.ToString(), resolved["incidentId"]?.ToString());
            Assert.AreEqual("2026-02-09T14:30:45Z", created["timestamp"]?.ToString());
            Assert.AreEqual("2026-02-09T14:31:45Z", resolved["timestamp"]?.ToString());
        }

        [TestMethod]
        public void AWSDevOps_Payload_IncludesInstanceAndCloudIdentity()
        {
            var channel = new AWSDevOpsNotificationChannel();
            var alert = CreateTestAlert(connectionId: "sqlvm01.contoso.com", instanceDisplayName: "PROD-SQL-01");
            alert.CloudProvider = "Azure";
            alert.CloudRegion = "uksouth";
            alert.CloudAccountID = "00000000-0000-0000-0000-000000000001";
            alert.CloudResourceID = "/subscriptions/00000000-0000-0000-0000-000000000001/resourceGroups/rg/providers/Microsoft.Compute/virtualMachines/sqlvm01";

            var payload = ParsePayload(channel.GetPayload(alert, DateTime.UtcNow));
            var description = payload["description"]!.ToString();

            Assert.AreEqual($"{DefaultAlertName} on PROD-SQL-01", payload["title"]?.ToString());
            StringAssert.StartsWith(description, "SQL Server instance: PROD-SQL-01 (sqlvm01.contoso.com)");
            StringAssert.Contains(description, "Region: uksouth");
            StringAssert.Contains(description, "Subscription ID: 00000000-0000-0000-0000-000000000001");
            StringAssert.Contains(description, alert.CloudResourceID);
            StringAssert.Contains(description, DefaultMessage);
            Assert.AreEqual("uksouth", payload["data"]!["metadata"]!["region"]?.ToString());
        }

        [TestMethod]
        public void AWSDevOps_Payload_OmitsCloudMetadataWhenNotAvailable()
        {
            var channel = new AWSDevOpsNotificationChannel();
            var payload = ParsePayload(channel.GetPayload(CreateTestAlert(), DateTime.UtcNow));

            Assert.IsNull(payload["data"]!["metadata"]);
            StringAssert.StartsWith(payload["description"]!.ToString(), $"SQL Server instance: {DefaultInstanceDisplayName}");
            Assert.IsFalse(channel.SupportsConsolidation);
        }

        [TestMethod]
        public void Teams_Payload_IsAdaptiveCardMessage()
        {
            var channel = new TeamsNotificationChannel();
            var payload = ParsePayload(channel.GetPayload(CreateTestAlert()));

            Assert.AreEqual("message", payload["type"]?.ToString());
            var attachment = payload["attachments"]![0]!;
            Assert.AreEqual("application/vnd.microsoft.card.adaptive", attachment["contentType"]?.ToString());
            var card = attachment["content"]!;
            Assert.AreEqual("AdaptiveCard", card["type"]?.ToString());
            Assert.AreEqual("1.4", card["version"]?.ToString());
            StringAssert.Contains(card.ToString(), $"{DefaultAlertName} [Active]");
            StringAssert.Contains(card.ToString(), DefaultInstanceDisplayName);
            StringAssert.Contains(card.ToString(), DefaultMessage);
        }

        [TestMethod]
        public void Teams_Payload_HandlesSpecialCharacters()
        {
            var channel = new TeamsNotificationChannel();
            const string message = "Line \"one\" with \\backslash\\\r\nLine two 🚨\n\nLine four after blank";
            var payload = ParsePayload(channel.GetPayload(CreateTestAlert(message: message, instanceDisplayName: "SQL\\\"PROD\"")));

            var textBlocks = payload["attachments"]![0]!["content"]!["body"]!
                .Where(b => b["type"]?.ToString() == "TextBlock")
                .ToList();
            Assert.AreEqual(3, textBlocks.Count);
            Assert.AreEqual("Line \"one\" with \\backslash\\", textBlocks[0]["text"]?.ToString());
            Assert.AreEqual("Line two 🚨", textBlocks[1]["text"]?.ToString());
            Assert.AreEqual("None", textBlocks[1]["spacing"]?.ToString());
            Assert.AreEqual("Medium", textBlocks[2]["spacing"]?.ToString());
            StringAssert.Contains(payload.ToString(), "SQL\\\\\\\"PROD\\\"");
        }

        [TestMethod]
        public void Teams_Payload_TruncatesLongText()
        {
            var channel = new TeamsNotificationChannel();
            var payload = channel.GetPayload(CreateTestAlert(message: new string('x', TeamsNotificationChannel.MaxTextLength * 2)));

            ParsePayload(payload);
            Assert.IsTrue(payload.Length < 28 * 1024, $"Payload is {payload.Length} chars");
            StringAssert.Contains(payload, "(truncated)");
        }

        [TestMethod]
        [DataRow("\\", DisplayName = "Backslashes expanded by JSON escaping")]
        [DataRow("🚨", DisplayName = "Multi-byte UTF-8")]
        [DataRow("x\n", DisplayName = "TextBlock per line")]
        public void Teams_Payload_LimitsSerializedSize(string repeat)
        {
            var channel = new TeamsNotificationChannel();
            var message = string.Concat(Enumerable.Repeat(repeat, TeamsNotificationChannel.MaxTextLength));
            var payload = channel.GetPayload(CreateTestAlert(message: message));

            ParsePayload(payload);
            var size = System.Text.Encoding.UTF8.GetByteCount(payload);
            Assert.IsTrue(size <= TeamsNotificationChannel.MaxPayloadBytes, $"Payload is {size} bytes");
            StringAssert.Contains(payload, "(truncated)");
        }

        [TestMethod]
        public void Teams_Payload_UsesStyleForStatus()
        {
            var channel = new TeamsNotificationChannel();
            string Style(Alert a) => ParsePayload(channel.GetPayload(a))["attachments"]![0]!["content"]!["body"]![0]!["style"]!.ToString();

            Assert.AreEqual("attention", Style(CreateTestAlert(priority: Alert.Priorities.Critical)));
            Assert.AreEqual("good", Style(CreateTestAlert(isResolved: true)));
        }

        [TestMethod]
        public void Teams_Payload_UsesCustomTemplate()
        {
            var channel = new TeamsNotificationChannel { MessageTemplate = (JsonString)"{\"text\":\"{Title} {Text}\"}" };
            var payload = ParsePayload(channel.GetPayload(CreateTestAlert(message: "a \"quoted\" message")));

            Assert.AreEqual($"{DefaultAlertName}[Active] a \"quoted\" message", payload["text"]?.ToString());
        }

        [TestMethod]
        public void Teams_Payload_ReplyToMessageId_OnlyWhenThreadKeyStored()
        {
            var channel = new TeamsNotificationChannel();
            var alert = CreateTestAlert();
            Assert.IsNull(ParsePayload(channel.GetPayload(alert))[TeamsNotificationChannel.ReplyToMessageIdProperty]);

            alert.CustomThreadKey = "1727856412345";
            Assert.AreEqual("1727856412345", ParsePayload(channel.GetPayload(alert))[TeamsNotificationChannel.ReplyToMessageIdProperty]?.ToString());

            channel.MessageTemplate = (JsonString)"{\"text\":\"{Title}\"}";
            Assert.AreEqual("1727856412345", ParsePayload(channel.GetPayload(alert))[TeamsNotificationChannel.ReplyToMessageIdProperty]?.ToString());
        }

        [TestMethod]
        [DataRow(" 1727856412345 ", null, "1727856412345", DisplayName = "Header")]
        [DataRow("1727856412345", "{\"messageId\":\"999\"}", "1727856412345", DisplayName = "Header preferred over body")]
        [DataRow(null, "{\"messageId\":\"1727856412345\"}", "1727856412345", DisplayName = "JSON body")]
        [DataRow(null, "{\"MessageID\":1727856412345}", "1727856412345", DisplayName = "JSON body case insensitive")]
        [DataRow(null, "1727856412345", "1727856412345", DisplayName = "Numeric body")]
        [DataRow(null, "\"1727856412345\"", "1727856412345", DisplayName = "Quoted numeric body")]
        [DataRow(null, "", null, DisplayName = "Empty body")]
        [DataRow(null, "Accepted", null, DisplayName = "Text body")]
        [DataRow(null, "{\"id\":\"1727856412345\"}", null, DisplayName = "JSON without messageId")]
        [DataRow(null, "{not json", null, DisplayName = "Invalid JSON")]
        public void Teams_GetMessageId(string header, string body, string expected)
        {
            Assert.AreEqual(expected, TeamsNotificationChannel.GetMessageId(header, body));
        }

        [TestMethod]
        public void Teams_GetMessageId_RejectsTooLong()
        {
            Assert.IsNull(TeamsNotificationChannel.GetMessageId(new string('1', 257), null));
        }

        [TestMethod]
        public void Teams_Validate_RequiresHttpsUrl()
        {
            var channel = new TeamsNotificationChannel { ChannelName = DefaultChannelName, WebhookUrl = "http://example.com/workflow" };
            var results = channel.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(channel)).ToList();
            Assert.AreEqual(1, results.Count);

            channel.WebhookUrl = "https://example.environment.api.powerplatform.com/powerautomate/automations/direct/workflows/abc/triggers/manual/paths/invoke?sig=xyz";
            Assert.AreEqual(0, channel.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(channel)).Count());
        }

        [TestMethod]
        [DataRow("[\"{Text}\"]", 1, DisplayName = "Array")]
        [DataRow("\"{Text}\"", 1, DisplayName = "String")]
        [DataRow("{\"text\":\"{Text}\"}", 0, DisplayName = "Object")]
        public void Teams_Validate_TemplateMustBeObject(string template, int expectedErrors)
        {
            var channel = new TeamsNotificationChannel { ChannelName = DefaultChannelName, WebhookUrl = "https://example.com/workflow", MessageTemplate = (JsonString)template };
            Assert.AreEqual(expectedErrors, channel.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(channel)).Count());
        }

        private static JObject ParsePayload(string json) =>
            // Keep ISO 8601 values as strings rather than letting Json.NET convert them to DateTime
            JsonConvert.DeserializeObject<JObject>(json, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None })!;

        private static Alert CreateTestAlert(
            bool isResolved = false,
            string alertName = DefaultAlertName,
            Alert.Priorities priority = Alert.Priorities.High1,
            DateTime? triggerDate = null,
            string message = DefaultMessage,
            string connectionId = DefaultConnectionId,
            string instanceDisplayName = DefaultInstanceDisplayName,
            string alertType = DefaultAlertType)
        {
            return new Alert
            {
                AlertID = 1,
                AlertName = alertName,
                Priority = priority,
                TriggerDate = triggerDate ?? DefaultTriggerDate,
                Message = message,
                ConnectionID = connectionId,
                InstanceDisplayName = instanceDisplayName,
                AlertType = alertType,
                IsResolved = isResolved
            };
        }

        private static EmailNotificationChannel CreateEmailChannel(
            string toEmail = DefaultToEmail,
            string resolutionToEmail = DefaultResolutionToEmail,
            string channelName = DefaultChannelName)
        {
            return new EmailNotificationChannel
            {
                ChannelName = channelName,
                ToEmail = toEmail,
                ResolutionToEmail = resolutionToEmail
            };
        }

        [TestMethod]
        public void GetRecipientEmail_UnresolvedAlert_UsesToEmail()
        {
            // Arrange
            var testAlert = CreateTestAlert(isResolved: false);
            var emailChannel = CreateEmailChannel();

            // Act
            var result = emailChannel.GetRecipientEmail(testAlert);

            // Assert
            Assert.AreEqual("to@example.com", result, "Unresolved alerts should use ToEmail");
        }

        [TestMethod]
        public void GetRecipientEmail_ResolvedAlert_UsesResolutionToEmail()
        {
            // Arrange
            var testAlert = CreateTestAlert(isResolved: true);
            var emailChannel = CreateEmailChannel();

            // Act
            var result = emailChannel.GetRecipientEmail(testAlert);

            // Assert
            Assert.AreEqual("resolved@example.com", result, "Resolved alerts should use ResolutionToEmail when configured");
        }

        [TestMethod]
        public void GetRecipientEmail_ResolvedAlert_FallsBackToToEmail_WhenResolutionToEmailNotConfigured()
        {
            // Arrange
            var testAlert = CreateTestAlert(isResolved: true);
            var emailChannel = CreateEmailChannel(resolutionToEmail: null!);

            // Act
            var result = emailChannel.GetRecipientEmail(testAlert);

            // Assert
            Assert.AreEqual("to@example.com", result, "Resolved alerts should fall back to ToEmail when ResolutionToEmail is not configured");
        }

        [TestMethod]
        public void GetRecipientEmail_ResolvedAlert_FallsBackToToEmail_WhenResolutionToEmailIsEmpty()
        {
            // Arrange
            var testAlert = CreateTestAlert(isResolved: true);
            var emailChannel = CreateEmailChannel(resolutionToEmail: "   ");

            // Act
            var result = emailChannel.GetRecipientEmail(testAlert);

            // Assert
            Assert.AreEqual("to@example.com", result, "Resolved alerts should fall back to ToEmail when ResolutionToEmail is whitespace");
        }

        [TestMethod]
        public void GetRecipients_SingleAddress_IsNamedFromChannel()
        {
            var emailChannel = CreateEmailChannel();

            var recipient = emailChannel.GetRecipients(CreateTestAlert(isResolved: false)).Single();
            Assert.AreEqual("to@example.com", recipient.Address);
            Assert.AreEqual(DefaultChannelName, recipient.Name, "Defaults to the channel name");

            emailChannel.To = "Ops";
            Assert.AreEqual("Ops", emailChannel.GetRecipients(CreateTestAlert(isResolved: false)).Single().Name);

            recipient = emailChannel.GetRecipients(CreateTestAlert(isResolved: true)).Single();
            Assert.AreEqual("resolved@example.com", recipient.Address);
            Assert.AreEqual("resolved@example.com", recipient.Name, "Defaults to the resolution address");

            emailChannel.ResolutionTo = "Resolved";
            Assert.AreEqual("Resolved", emailChannel.GetRecipients(CreateTestAlert(isResolved: true)).Single().Name);
        }

        [TestMethod]
        public void GetRecipients_SingleAddressWithName_KeepsItsOwnName()
        {
            var emailChannel = CreateEmailChannel(toEmail: "Jane <jane@example.com>");

            var recipient = emailChannel.GetRecipients(CreateTestAlert(isResolved: false)).Single();

            Assert.AreEqual("jane@example.com", recipient.Address);
            Assert.AreEqual("Jane", recipient.Name);
        }

        [TestMethod]
        public void GetRecipients_MultipleAddresses_ReturnsEach()
        {
            var emailChannel = CreateEmailChannel(
                toEmail: "a@example.com;b@example.com; \"Doe, Jane\" <jane@example.com>; A@example.com;",
                resolutionToEmail: "c@example.com; d@example.com");
            emailChannel.To = "Ops";
            emailChannel.ResolutionTo = "Resolved";

            var recipients = emailChannel.GetRecipients(CreateTestAlert(isResolved: false));
            CollectionAssert.AreEqual(new[] { "a@example.com", "b@example.com", "jane@example.com" }, recipients.Select(r => r.Address).ToArray());
            Assert.IsTrue(string.IsNullOrEmpty(recipients[0].Name), "One name can't describe several people");
            Assert.AreEqual("Doe, Jane", recipients[2].Name);

            recipients = emailChannel.GetRecipients(CreateTestAlert(isResolved: true));
            CollectionAssert.AreEqual(new[] { "c@example.com", "d@example.com" }, recipients.Select(r => r.Address).ToArray());
            Assert.IsTrue(recipients.All(r => string.IsNullOrEmpty(r.Name)));
        }

        [TestMethod]
        public void GetRecipients_ResolutionToEmailWithOnlySeparators_FallsBackToToEmail()
        {
            var emailChannel = CreateEmailChannel(resolutionToEmail: " ; ");

            Assert.AreEqual("to@example.com", emailChannel.GetRecipients(CreateTestAlert(isResolved: true)).Single().Address);
        }

        [TestMethod]
        [DataRow("a@example.com", null, null)]
        [DataRow("a@example.com; Ops <b@example.com>", "c@example.com;d@example.com", null)]
        [DataRow(null, null, "Email to is required")]
        [DataRow(" ; ", null, "Email to is required")]
        [DataRow("a@example.com; not valid; b@", null, "To Email has addresses that aren't valid: not valid; b@")]
        [DataRow("a@example.com", "c@example.com; oops", "Resolution To Email has addresses that aren't valid: oops")]
        public void Validate_EmailAddresses(string toEmail, string resolutionToEmail, string expectedError)
        {
            var emailChannel = CreateEmailChannel(toEmail, resolutionToEmail);
            emailChannel.EmailServerID = 1;

            var errors = emailChannel.Validate(new ValidationContext(emailChannel)).Select(r => r.ErrorMessage).ToArray();

            CollectionAssert.AreEqual(expectedError == null ? Array.Empty<string>() : new[] { expectedError }, errors);
        }
    }
}
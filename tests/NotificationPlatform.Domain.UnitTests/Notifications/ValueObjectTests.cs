using NotificationPlatform.Domain.Common;
using NotificationPlatform.Domain.Notifications;
using NotificationPlatform.Domain.Notifications.ValueObjects;
using static NotificationPlatform.Domain.UnitTests.TestData;

namespace NotificationPlatform.Domain.UnitTests.Notifications;

public sealed class TenantIdTests
{
    [Theory]
    [InlineData("acme")]
    [InlineData("Acme-Corp_01.eu")]
    [InlineData("7eleven")]
    public void Accepts_valid_ids(string value) => TenantId.Create(value).Value.ShouldBe(value);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("-leading-dash")]
    [InlineData("has space")]
    [InlineData("tenant/../other")]
    [InlineData("ümlaut")]
    public void Rejects_invalid_ids(string? value) =>
        Should.Throw<DomainException>(() => TenantId.Create(value)).Code.ShouldBe(NotificationErrors.InvalidTenantId);

    [Fact]
    public void Rejects_ids_over_max_length() =>
        Should.Throw<DomainException>(() => TenantId.Create(new string('a', TenantId.MaxLength + 1)));

    [Fact]
    public void Has_value_equality() => TenantId.Create("acme").ShouldBe(TenantId.Create("acme"));
}

public sealed class IdempotencyKeyTests
{
    [Theory]
    [InlineData("0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("order:42/retry#1")]
    public void Accepts_visible_ascii(string value) => IdempotencyKey.Create(value).Value.ShouldBe(value);

    [Fact]
    public void Is_case_sensitive_and_not_trimmed() =>
        IdempotencyKey.Create("ABC").ShouldNotBe(IdempotencyKey.Create("abc"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" padded ")]
    [InlineData("tab\tinside")]
    [InlineData("naïve")]
    public void Rejects_invalid_keys(string? value) =>
        Should.Throw<DomainException>(() => IdempotencyKey.Create(value)).Code.ShouldBe(NotificationErrors.InvalidIdempotencyKey);

    [Fact]
    public void Rejects_keys_over_max_length() =>
        Should.Throw<DomainException>(() => IdempotencyKey.Create(new string('k', IdempotencyKey.MaxLength + 1)));
}

public sealed class EmailAddressTests
{
    [Theory]
    [InlineData("jane@example.com")]
    [InlineData("jane.doe+alerts@sub.example.co.uk")]
    public void Accepts_bare_addresses(string value) => EmailAddress.Create(value).Value.ShouldBe(value);

    [Fact]
    public void Trims_surrounding_whitespace() =>
        EmailAddress.Create("  jane@example.com ").Value.ShouldBe("jane@example.com");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-an-email")]
    [InlineData("\"Jane\" <jane@example.com>")]
    [InlineData("jane@example.com\r\nBcc: victim@example.com")]
    [InlineData("a@b.com, c@d.com")]
    public void Rejects_invalid_or_dangerous_input(string? value) =>
        Should.Throw<DomainException>(() => EmailAddress.Create(value)).Code.ShouldBe(NotificationErrors.InvalidRecipient);

    [Fact]
    public void Rejects_addresses_over_max_length() =>
        Should.Throw<DomainException>(() => EmailAddress.Create(new string('a', EmailAddress.MaxLength) + "@x.io"));
}

public sealed class EmailContentTests
{
    [Fact]
    public void Trims_subject_but_preserves_body_formatting()
    {
        var content = EmailContent.Create("  Hi  ", "\n  indented body\n");

        content.Subject.ShouldBe("Hi");
        content.Body.ShouldBe("\n  indented body\n");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("Hello\r\nBcc: victim@example.com")]
    [InlineData("Line\nbreak")]
    public void Rejects_invalid_subjects(string? subject) =>
        Should.Throw<DomainException>(() => EmailContent.Create(subject, "body")).Code.ShouldBe(NotificationErrors.InvalidSubject);

    [Fact]
    public void Rejects_subjects_over_max_length() =>
        Should.Throw<DomainException>(() => EmailContent.Create(new string('s', EmailContent.MaxSubjectLength + 1), "body"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \n\t ")]
    public void Rejects_blank_bodies(string? body) =>
        Should.Throw<DomainException>(() => EmailContent.Create("Hi", body)).Code.ShouldBe(NotificationErrors.InvalidBody);

    [Fact]
    public void Rejects_bodies_over_max_length() =>
        Should.Throw<DomainException>(() => EmailContent.Create("Hi", new string('b', EmailContent.MaxBodyLength + 1)));

    [Fact]
    public void ToString_does_not_leak_the_body() =>
        EmailContent.Create("Hi", "secret reset token 123").ToString().ShouldNotContain("secret");
}

public sealed class RequestFingerprintTests
{
    [Fact]
    public void Compares_by_content_not_by_reference()
    {
        var bytes = new byte[RequestFingerprint.Length];
        bytes[0] = 42;

        RequestFingerprint.FromBytes(bytes).ShouldBe(RequestFingerprint.FromBytes(bytes.ToArray()));
        Fingerprint("a").ShouldNotBe(Fingerprint("b"));
    }

    [Fact]
    public void Defensively_copies_input_and_output()
    {
        var bytes = new byte[RequestFingerprint.Length];
        var fingerprint = RequestFingerprint.FromBytes(bytes);

        bytes[0] = 1;                    // mutate the source
        fingerprint.ToArray()[1] = 1;    // mutate an exported copy

        fingerprint.ToArray().ShouldAllBe(b => b == 0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    [InlineData(33)]
    public void Requires_exactly_32_bytes(int length) =>
        Should.Throw<ArgumentException>(() => RequestFingerprint.FromBytes(new byte[length]));
}

public sealed class DeliveryErrorTests
{
    [Fact]
    public void Truncates_long_messages_instead_of_failing()
    {
        var error = DeliveryError.Create("Timeout", new string('x', DeliveryError.MaxMessageLength + 500));

        error.Message.Length.ShouldBe(DeliveryError.MaxMessageLength);
    }

    [Fact]
    public void Substitutes_a_placeholder_for_blank_messages() =>
        DeliveryError.Create("Timeout", "  ").Message.ShouldBe("(no detail provided)");

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Requires_a_code(string code) =>
        Should.Throw<ArgumentException>(() => DeliveryError.Create(code, "msg"));

    [Fact]
    public void Rejects_overlong_codes() =>
        Should.Throw<ArgumentOutOfRangeException>(() => DeliveryError.Create(new string('c', 51), "msg"));
}

public sealed class AttemptExecutionTests
{
    [Fact]
    public void Rejects_completion_before_start() =>
        Should.Throw<ArgumentException>(() => AttemptExecution.Create(MessageId, "Smtp", Now, Now.AddSeconds(-1)));

    [Fact]
    public void Rejects_empty_message_id() =>
        Should.Throw<ArgumentException>(() => AttemptExecution.Create(Guid.Empty, "Smtp", Now, Now));

    [Fact]
    public void Normalizes_to_utc_and_exposes_duration()
    {
        var start = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.FromHours(2));

        var execution = AttemptExecution.Create(MessageId, "Smtp", start, start.AddMilliseconds(300));

        execution.StartedAt.Offset.ShouldBe(TimeSpan.Zero);
        execution.Duration.ShouldBe(TimeSpan.FromMilliseconds(300));
    }
}

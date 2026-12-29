using Connected.Collections.Queues;
using System.Collections.Immutable;
using Connected.ServiceModel.Cdn.Smtp.Recipients;
using Connected.ServiceModel.Cdn.Smtp.Recipients.Dtos;
using Connected.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Connected.ServiceModel.Cdn.Smtp.Agent;

internal sealed class SmtpMessageQueueHost
	: QueueHost<SmtpMessageQueueMessage, ISmtpMessageQueueCache>
{
	public SmtpMessageQueueHost()
	{
		QueueSize = 2;
		Timer = TimeSpan.FromSeconds(3);
	}

	/// <summary>
	/// A message the queue gave up on (expired or out of attempts) never reached the action, which would leave the
	/// recipient looking as if it is still waiting. Mark it as failed so it shows.
	/// </summary>
	protected override async Task OnDiscarded(IServiceProvider services, SmtpMessageQueueMessage message)
	{
		if (message.Dto is not IPrimaryKeyDto<long> dto)
			return;

		var recipients = services.GetRequiredService<ISmtpMessageRecipientService>();
		var recipient = await recipients.Select(dto);

		if (recipient is null || recipient.Status is SmtpMessageRecipientStatus.Sent or SmtpMessageRecipientStatus.Error)
			return;

		await recipients.Update(DtoFactory.Create<IUpdateSmtpMessageRecipientDto>(f =>
		{
			f.Id = recipient.Id;
			f.Status = SmtpMessageRecipientStatus.Error;
		}));
	}
}

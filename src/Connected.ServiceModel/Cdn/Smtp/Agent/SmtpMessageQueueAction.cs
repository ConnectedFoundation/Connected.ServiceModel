using Connected.Authentication;
using Connected.Collections.Concurrent;
using Connected.Collections.Queues;
using Connected.Entities;
using Connected.ServiceModel.Cdn.Smtp.Agent.Connections;
using Connected.ServiceModel.Cdn.Smtp.Agent.Connections.Dtos;
using Connected.ServiceModel.Cdn.Smtp.Dtos;
using Connected.ServiceModel.Cdn.Smtp.Recipients;
using Connected.ServiceModel.Cdn.Smtp.Recipients.Dtos;
using Connected.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace Connected.ServiceModel.Cdn.Smtp.Agent;

internal sealed class SmtpMessageQueueAction(
	ISmtpMessageService messages,
	ISmtpMessageRecipientService recipients,
	ISmtpConnectionService connections,
	SmtpMessageProcessor processor,
	IMiddlewareService middlewareService,
	ILogger<SmtpMessageQueueAction> logger)
	: QueueAction<IPrimaryKeyDto<long>>, IDisposable
{
	/// <summary>The longest a server's request to retry later is followed, in minutes.</summary>
	private const int MaxRetryDelayMinutes = 60;

	private TimeoutTask? _task;
	private CancellationTokenSource? _cts;
	private CancellationTokenRegistration _registration;

	protected override async Task OnInvoke()
	{
		_cts = new();
		/*
		 * The queue token lives as long as the host, so the registration must be disposed,
		 * otherwise the token keeps this action and its whole scope alive.
		 */
		_registration = Cancel.Register(() =>
		{
			_cts.Cancel();
		});

		var recipient = (await recipients.Select(Dto)).Required();

		if (recipient.Status == SmtpMessageRecipientStatus.Sent)
		{
			logger.LogInformation("Recipient {Id} was already sent.", Dto.Id);
			return;
		}

		var smtpMessage = await messages.Select(DtoFactory.Create<IPrimaryKeyDto<long>>(f => f.Id = recipient.Head));

		if (smtpMessage is null)
		{
			logger.LogWarning("{Message} ({Id})", SR.WrnMessageNotFound, Dto.Id);
			await Save(recipient, SmtpMessageRecipientStatus.Error);
			return;
		}

		if (Message.Expire <= DateTimeOffset.UtcNow)
		{
			logger.LogWarning("{Message} ({Id})", SR.WrnExpired, Dto.Id);
			await Save(recipient, SmtpMessageRecipientStatus.Error);
			return;
		}

		await Ping();

		_task = new TimeoutTask(Lease, TimeSpan.FromSeconds(10), Lifespan, TimeSpan.FromMinutes(1), Cancel);

		_task.Start();

		try
		{
			await Invoke(smtpMessage, recipient);
		}
		finally
		{
			_task.Stop();
		}
	}

	private async Task Invoke(ISmtpMessage message, ISmtpMessageRecipient recipient)
	{
		if (!await SendByMiddleware(message, recipient))
			await SendNative(message, recipient);
	}

	private async Task<bool> SendByMiddleware(ISmtpMessage message, ISmtpMessageRecipient recipient)
	{
		var middlewares = await middlewareService.Query<ISmtpMessageDispatcher>(_cts?.Token);
		var dispatcherDto = DtoFactory.Create<ISmtpMessageDispatcherDto>(f =>
		{
			f.Message = message;
			f.Recipient = recipient;
		});

		foreach (var middleware in middlewares)
		{
			bool handled;

			try
			{
				handled = await middleware.Invoke(dispatcherDto);
			}
			catch (SmtpException ex)
			{
				var policy = new ResendPolicy(ex);

				await Fail(recipient, ex.Message, policy.Delay);

				throw;
			}
			catch (OperationCanceledException)
			{
				await Fail(recipient, SR.ErrSendMailCancelled, 1);

				throw;
			}
			catch (Exception ex)
			{
				await Fail(recipient, ex.Message, 1);

				throw;
			}

			if (handled)
			{
				await Success(recipient);

				return true;
			}
		}

		return false;
	}

	private async Task SendNative(ISmtpMessage message, ISmtpMessageRecipient recipient)
	{
		var domain = SmtpUtils.ResolveEmailDomain(recipient.Email);

		if (domain is null)
		{
			logger.LogWarning("{Message} {Domain}", SR.WrnCouldNotResolveDomain, recipient.Email);
			await Save(recipient, SmtpMessageRecipientStatus.Error);
			return;
		}

		var dto = DtoFactory.Create<ISelectSmtpConnectionDto>(f => f.Domain = domain);
		var connection = await connections.Select(dto);

		if (connection is null)
		{
			logger.LogWarning("{Message} {Id}", SR.WrnCouldNotReceiveConnection, message.Id);

			throw new NullReferenceException(SR.WrnCouldNotReceiveConnection);
		}

		await SendMail(connection, message, recipient);
	}

	private async Task Lease()
	{
		logger.LogWarning("{Message} ({Id})", SR.WrnPingNeeded, Dto.Id);

		await Ping();
	}

	private async Task Lifespan()
	{
		logger.LogWarning("{Message} ({Id})", SR.WrnLifespan, Dto.Id);

		_cts?.Cancel();
	}

	private async Task SendMail(ISmtpConnection connection, ISmtpMessage message, ISmtpMessageRecipient recipient)
	{
		try
		{
			var address = MailboxAddress.Parse(recipient.Email);
			var email = await processor.Invoke(message, recipient);
			var token = _cts == null ? Cancel : _cts.Token;

			connection.Connect(token);
			connection.Send(token, email, recipient.Email);
		}
		catch (SmtpException ex)
		{
			var policy = new ResendPolicy(ex);

			connection.Disconnect();

			await Fail(recipient, ex.Message, policy.Delay);

			throw;
		}
		catch (OperationCanceledException)
		{
			connection.Disconnect();

			await Fail(recipient, SR.ErrSendMailCancelled, 1);

			throw;
		}
		catch (Exception ex)
		{
			connection.Disconnect();

			await Fail(recipient, ex.Message, 1);

			throw;
		}

		await Success(recipient);
	}

	private async Task Success(ISmtpMessageRecipient recipient)
	{
		await Save(recipient, SmtpMessageRecipientStatus.Sent);
	}

	private async Task Fail(ISmtpMessageRecipient recipient, string message, int delay)
	{
		logger.LogError("{Message}", message);

		/*
		 * Error is final for whoever reads the status (a notice is failed for good on it), so it is written only when no
		 * attempt is left. Until then the recipient keeps waiting and the message is retried later.
		 */
		if (Message.DequeueCount >= Message.MaxDequeueCount)
		{
			await Save(recipient, SmtpMessageRecipientStatus.Error);

			return;
		}

		await Postpone(TimeSpan.FromMinutes(Math.Clamp(delay, 1, MaxRetryDelayMinutes)));
	}

	/// <summary>
	/// Writes the status of the recipient in a scope of its own and commits it.
	/// </summary>
	/// <remarks>
	/// A failed attempt throws, which rolls back the scope of the job, so a status written there would be lost. Sent is
	/// committed at once for the same reason: once the mail has left, a later failure must not turn it into an error
	/// and send it again.
	/// </remarks>
	private static async Task Save(ISmtpMessageRecipient recipient, SmtpMessageRecipientStatus status)
	{
		await using var scope = await Scope.Create().WithSystemIdentity();

		await scope.ServiceProvider.GetRequiredService<ISmtpMessageRecipientService>().Update(DtoFactory.Create<IUpdateSmtpMessageRecipientDto>(f =>
		{
			f.Id = recipient.Id;
			f.Status = status;
		}));

		await scope.Commit();
	}

	protected override void OnDisposing()
	{
		_registration.Dispose();

		_cts?.Cancel();
		_cts?.Dispose();

		_task?.Stop();
		_task?.Dispose();
	}
}

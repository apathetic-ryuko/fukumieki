using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Tinkoff.InvestApi.V1;

namespace Fukumieki;

internal sealed partial class TBankPortfolio : ITradingBroker
{
    public async Task<MarketClosePosition?> ReadMarketClosePositionAsync(
        string accountId, string instrumentId, CancellationToken cancellation)
    {
        try
        {
            var instrument = _instruments.GetValueOrDefault(instrumentId) ??
                (await _client.Instruments.GetInstrumentByAsync(new InstrumentRequest
                {
                    Id = instrumentId,
                    IdType = Guid.TryParse(instrumentId, out _) ? InstrumentIdType.Uid : InstrumentIdType.Figi
                }, deadline: Deadline(), cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false)).Instrument;
            if (instrument is null)
                throw new MarketCloseException("Брокер не вернул данные инструмента.");

            var status = await _client.MarketData.GetTradingStatusAsync(new GetTradingStatusRequest
            {
                InstrumentId = instrumentId
            }, deadline: Deadline(), cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
            var orders = await _client.Orders.GetOrdersAsync(new GetOrdersRequest { AccountId = accountId },
                deadline: Deadline(), cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
            var positions = await _operations.GetPositionsAsync(new PositionsRequest { AccountId = accountId },
                deadline: Deadline(), cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
            if (positions.LimitsLoadingInProgress)
                throw new MarketCloseException("Брокер ещё обновляет доступные остатки. Попробуйте позже.");

            bool Matches(string uid, string figi) =>
                (uid.Length > 0 && (uid == instrumentId || uid == instrument.Uid)) ||
                (figi.Length > 0 && (figi == instrumentId || figi == instrument.Figi));

            var hasOrder = orders.Orders.Any(order => Matches(order.InstrumentUid, order.Figi));
            var available = status.ApiTradeAvailableFlag && status.MarketOrderAvailableFlag;
            var security = positions.Securities.SingleOrDefault(row => Matches(row.InstrumentUid, row.Figi));
            if (security is not null)
                return new MarketClosePosition(security.Balance, instrument.Lot,
                    hasOrder || security.Blocked != 0 || security.ExchangeBlocked, available);
            var future = positions.Futures.SingleOrDefault(row => Matches(row.InstrumentUid, row.Figi));
            if (future is not null)
                return new MarketClosePosition(future.Balance, instrument.Lot, hasOrder || future.Blocked != 0, available);
            if (positions.Options.Any(row => Matches(row.InstrumentUid, "")))
                throw new MarketCloseException("Рыночное закрытие опциона через API недоступно.");
            return null;
        }
        catch (RpcException error)
        {
            cancellation.ThrowIfCancellationRequested();
            throw BrokerError(error);
        }
    }

    public async Task<OrderExecution> SubmitOrderAsync(TradingOrder order, CancellationToken cancellation)
    {
        var request = new PostOrderRequest
        {
            AccountId = order.AccountId,
            InstrumentId = order.InstrumentId,
            OrderId = order.RequestId.ToString(),
            Quantity = order.Lots,
            Direction = order.Side == TradeSide.Buy ? OrderDirection.Buy : OrderDirection.Sell,
            OrderType = order.Kind switch
            {
                TradeOrderKind.Market => OrderType.Market,
                _ => throw new ArgumentOutOfRangeException(nameof(order))
            },
            ConfirmMarginTrade = false
        };
        try
        {
            var response = await _client.Orders.PostOrderAsync(request, deadline: Deadline(),
                cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
            return ReadExecution(response.ExecutionReportStatus, response.LotsRequested, response.LotsExecuted);
        }
        catch (RpcException error) when (error.StatusCode is StatusCode.InvalidArgument or StatusCode.FailedPrecondition
                                         or StatusCode.Unauthenticated or StatusCode.PermissionDenied)
        {
            throw BrokerError(error);
        }
        catch (RpcException error)
        {
            // A transport failure can arrive after the exchange accepted the order.
            throw new OrderSubmissionUncertainException(error);
        }
        catch (OperationCanceledException error)
        {
            throw new OrderSubmissionUncertainException(error);
        }
        catch (ObjectDisposedException error)
        {
            throw new OrderSubmissionUncertainException(error);
        }
    }

    public async Task<OrderExecution?> ReadOrderAsync(string accountId, Guid requestId, CancellationToken cancellation)
    {
        try
        {
            var state = await _client.Orders.GetOrderStateAsync(new GetOrderStateRequest
            {
                AccountId = accountId,
                OrderId = requestId.ToString(),
                OrderIdType = OrderIdType.Request
            }, deadline: Deadline(), cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
            return ReadExecution(state.ExecutionReportStatus, state.LotsRequested, state.LotsExecuted);
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.NotFound && !cancellation.IsCancellationRequested)
        {
            return null;
        }
        catch (RpcException error)
        {
            cancellation.ThrowIfCancellationRequested();
            throw BrokerError(error);
        }
    }

    private static OrderExecution ReadExecution(OrderExecutionReportStatus status, long requested, long executed) =>
        new(status switch
        {
            OrderExecutionReportStatus.ExecutionReportStatusFill => OrderExecutionStatus.Filled,
            OrderExecutionReportStatus.ExecutionReportStatusPartiallyfill => OrderExecutionStatus.PartiallyFilled,
            OrderExecutionReportStatus.ExecutionReportStatusNew => OrderExecutionStatus.Accepted,
            OrderExecutionReportStatus.ExecutionReportStatusCancelled => OrderExecutionStatus.Cancelled,
            OrderExecutionReportStatus.ExecutionReportStatusRejected => OrderExecutionStatus.Rejected,
            _ => OrderExecutionStatus.Unknown
        }, requested, executed);
}

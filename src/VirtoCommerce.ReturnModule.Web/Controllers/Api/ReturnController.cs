using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.Platform.Core.Common;
using VirtoCommerce.Platform.Core.Security;
using VirtoCommerce.Platform.Core.Settings;
using VirtoCommerce.ReturnModule.Core;
using VirtoCommerce.ReturnModule.Core.Models;
using VirtoCommerce.ReturnModule.Core.Models.Search;
using VirtoCommerce.ReturnModule.Core.Services;
using OrderPermissions = VirtoCommerce.OrdersModule.Core.ModuleConstants.Security.Permissions;

namespace VirtoCommerce.ReturnModule.Web.Controllers.Api
{
    [Route("api/return")]
    public class ReturnController : Controller
    {
        // One page of the returns list; a search is not an export.
        protected virtual int MaxSearchTake => 100;

        private readonly IReturnSearchService _returnSearchService;
        private readonly IReturnService _returnService;
        private readonly IReturnFlowService _returnFlowService;
        private readonly IReturnStateProvider _stateProvider;
        private readonly IReturnQuantityService _quantityService;
        private readonly ICustomerOrderService _orderService;
        private readonly ISettingsManager _settingsManager;
        private readonly ICustomerOrderDataProtectionService _orderDataProtectionService;

        public ReturnController(
            IReturnSearchService returnSearchService,
            IReturnService returnService,
            IReturnFlowService returnFlowService,
            IReturnStateProvider stateProvider,
            IReturnQuantityService quantityService,
            ICustomerOrderService orderService,
            ISettingsManager settingsManager,
            ICustomerOrderDataProtectionService orderDataProtectionService)
        {
            _returnSearchService = returnSearchService;
            _returnService = returnService;
            _returnFlowService = returnFlowService;
            _stateProvider = stateProvider;
            _quantityService = quantityService;
            _orderService = orderService;
            _settingsManager = settingsManager;
            _orderDataProtectionService = orderDataProtectionService;
        }

        /// <summary>
        /// Get return list
        /// </summary>
        [HttpPost]
        [Route("search")]
        [Authorize(ModuleConstants.Security.Permissions.Read)]
        public async Task<ActionResult<Return>> SearchReturns([FromBody] ReturnSearchCriteria criteria)
        {
            if (criteria == null)
            {
                return BadRequest();
            }

            // Without a response group the search used to embed each return's order; now it has to be asked for.
            var withOrders = EnumUtility.SafeParseFlags(criteria.ResponseGroup, ReturnResponseGroup.None).HasFlag(ReturnResponseGroup.WithOrders);
            criteria.ResponseGroup = ReturnResponseGroup.None.ToString();
            criteria.Take = Math.Clamp(criteria.Take, 0, MaxSearchTake);

            // Cloned: the prices the caller may not read are cleared on what is returned.
            var result = await _returnSearchService.SearchAsync(criteria, clone: true);
            await ReduceDetailsForCurrentUser(result.Results, withOrders);

            return Ok(result);
        }

        /// <summary>
        /// Find return by Id
        /// </summary>
        [HttpGet]
        [Route("{id}")]
        [Authorize(ModuleConstants.Security.Permissions.Read)]
        public async Task<ActionResult<Return>> GetReturnById(string id)
        {
            var result = await _returnService.GetByIdAsync(id, ReturnResponseGroup.None.ToString());

            if (result == null)
            {
                return NotFound();
            }

            var order = string.IsNullOrEmpty(result.OrderId) ? null : await _orderService.GetNoCloneAsync(result.OrderId);
            var availableQuantities = await GetAvailableQuantitiesAsync(order, id);
            await ReduceDetailsForCurrentUser([result], withOrders: true);

            foreach (var lineItem in result.LineItems)
            {
                lineItem.AvailableQuantity = availableQuantities.GetValueOrDefault(lineItem.OrderLineItemId ?? string.Empty);
            }

            return Ok(result);
        }

        /// <summary>
        /// Statuses an edit can give the return
        /// </summary>
        [HttpGet]
        [Route("{id}/available-statuses")]
        [Authorize(ModuleConstants.Security.Permissions.Read)]
        public async Task<ActionResult<string[]>> GetAvailableStatuses(string id)
        {
            var orderReturn = await _returnService.GetByIdAsync(id, ReturnResponseGroup.None.ToString());

            if (orderReturn == null)
            {
                return NotFound();
            }

            var statuses = await GetEditableStatusesAsync(orderReturn);

            return Ok(OfferOneSpelling(statuses, orderReturn.Status).ToArray());
        }

        /// <summary>
        /// Update return
        /// </summary>
        /// <param name="orderReturn"></param>
        /// <returns></returns>
        [HttpPut]
        [Route("")]
        [Authorize(ModuleConstants.Security.Permissions.Update)]
        public async Task<ActionResult> UpdateReturn([FromBody] Return orderReturn)
        {
            if (orderReturn == null)
            {
                return BadRequest();
            }

            var lineErrors = ValidateLines(orderReturn).ToList();

            if (lineErrors.Count > 0)
            {
                return BadRequest(lineErrors);
            }

            var storedReturn = string.IsNullOrEmpty(orderReturn.Id)
                ? null
                : await _returnService.GetByIdAsync(orderReturn.Id, ReturnResponseGroup.None.ToString());

            var errors = (await ValidateStatusChangeAsync(storedReturn, orderReturn))
                .Concat(ValidateLineIds(storedReturn, orderReturn))
                .Concat(ValidateLineChanges(storedReturn, orderReturn))
                .ToList();

            if (errors.Count == 0)
            {
                KeepDecisions(orderReturn, storedReturn);
                KeepStoredSnapshots(orderReturn, storedReturn);

                // Again with the order lines as stored: a line posted on another order line must not make room
                // for a second line on its own.
                errors.AddRange(ValidateLines(orderReturn));
            }

            if (errors.Count == 0)
            {
                // The order as stored, not as posted: the body could carry any quantities it likes.
                var order = string.IsNullOrEmpty(orderReturn.OrderId) ? null : await _orderService.GetNoCloneAsync(orderReturn.OrderId);
                await KeepPricesForCurrentUser(orderReturn, storedReturn, order);
                errors.AddRange(ValidateReturn(orderReturn, storedReturn, await GetAvailableQuantitiesAsync(order, orderReturn.Id)));
            }

            if (errors.Count > 0)
            {
                return BadRequest(errors);
            }

            await _returnService.SaveChangesAsync(new[] { orderReturn });

            return Ok(new { orderReturn.Id });
        }

        /// <summary>
        /// Approve, partly approve or decline a return, line by line
        /// </summary>
        [HttpPost]
        [Route("{id}/authorize")]
        [Authorize(ModuleConstants.Security.Permissions.Authorize)]
        public async Task<ActionResult<Return>> AuthorizeReturn(string id, [FromBody] ReturnAuthorizationRequest request)
        {
            if (request == null)
            {
                return BadRequest();
            }

            request.ReturnId = id;

            try
            {
                return Ok(await _returnFlowService.Authorize(request));
            }
            catch (ReturnFlowException ex) when (ex.Code == ReturnFlowError.ReturnNotFound)
            {
                return NotFound();
            }
            catch (ReturnFlowException ex)
            {
                return BadRequest(new { ex.Code, ex.Message });
            }
        }

        /// <summary>
        /// Delete return
        /// </summary>
        /// <param name="ids"></param>
        /// <returns></returns>
        [HttpDelete]
        [Route("")]
        [Authorize(ModuleConstants.Security.Permissions.Delete)]
        public async Task<ActionResult> DeleteReturn([FromQuery] string[] ids)
        {
            await _returnService.DeleteAsync(ids);
            return NoContent();
        }

        /// <summary>
        /// Returns available item quantities for the order with passed ID
        /// </summary>
        /// <param name="orderId"></param>
        /// <returns></returns>
        [HttpGet]
        [Route("available-quantities/{orderId}")]
        [Authorize(ModuleConstants.Security.Permissions.Read)]
        public async Task<ActionResult<Dictionary<string, int>>> GetAvailableQuantities(string orderId)
        {
            var order = await _orderService.GetNoCloneAsync(orderId);

            return Ok(await GetAvailableQuantitiesAsync(order, excludeReturnId: null));
        }

        // Ahead of the other checks, which read every line: a body without them failed with a 500. One line
        // per order line, as the storefront asks: the module finds a line by its order line, and each line
        // used to be measured against what is left as if the others did not exist.
        private static IEnumerable<string> ValidateLines(Return orderReturn)
        {
            if (orderReturn.LineItems.IsNullOrEmpty())
            {
                yield return "A return needs at least one line.";
                yield break;
            }

            if (orderReturn.LineItems.Any(x => x == null))
            {
                yield return "A return line is empty.";
                yield break;
            }

            var duplicate = orderReturn.LineItems
                .GroupBy(x => x.OrderLineItemId ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(x => x.Count() > 1);

            if (duplicate != null)
            {
                yield return $"Order line item '{duplicate.Key}' is listed more than once. Ask for the total on a single line.";
            }
        }

        // A line is saved by its id, so an id the return does not have is inserted as a new row: under the key of
        // another return's line, the database refused it with a 500. A new line comes without an id.
        private static IEnumerable<string> ValidateLineIds(Return storedReturn, Return orderReturn)
        {
            var foreignLineItem = orderReturn.LineItems.FirstOrDefault(x =>
                !string.IsNullOrEmpty(x.Id) && storedReturn?.LineItems.Any(stored => stored.Id.EqualsIgnoreCase(x.Id)) != true);

            if (foreignLineItem != null)
            {
                yield return $"Line '{foreignLineItem.Id}' is not a line of this return.";
            }
        }

        private IEnumerable<string> ValidateReturn(Return orderReturn, Return storedReturn, Dictionary<string, int> availableQuantities)
        {
            return orderReturn.LineItems
                .Where(item => item.Quantity < 1 ||
                               GetMeasuredQuantity(orderReturn, storedReturn, item) > availableQuantities.GetValueOrDefault(item.OrderLineItemId ?? string.Empty))
                .Select(x => $"LineItem {x.OrderLineItemId} has incorrect quantity")
                .ToList();
        }

        // A quantity being written is measured as asked, whatever the status, so a return saved straight into
        // one that holds nothing still cannot ask for more than is left. One already stored is measured by what
        // the line holds, so a return stays editable after the units it released are requested again.
        private int GetMeasuredQuantity(Return orderReturn, Return storedReturn, ReturnLineItem lineItem)
        {
            var storedLineItem = storedReturn?.LineItems.FirstOrDefault(x => x.Id.EqualsIgnoreCase(lineItem.Id));

            return storedLineItem == null || storedLineItem.Quantity != lineItem.Quantity
                ? lineItem.Quantity
                : _quantityService.GetHeldQuantity(orderReturn, lineItem);
        }

        // The ordered quantity less what the order's other returns hold, so a line approved in part frees the
        // rest. The storefront counts from the delivered quantity instead, which is all a buyer can send back.
        private async Task<Dictionary<string, int>> GetAvailableQuantitiesAsync(CustomerOrder order, string excludeReturnId)
        {
            if (order == null)
            {
                return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            }

            var heldQuantities = await _quantityService.GetHeldQuantities(order.Id, excludeReturnId);

            return order.Items.ToDictionary(
                x => x.Id,
                x => Math.Max(0, x.Quantity - (heldQuantities.TryGetValue(x.Id, out var held) ? held : 0)),
                StringComparer.OrdinalIgnoreCase);
        }

        // Kept as it is, or moved to a status the dictionary offers and an edit may set - the same list the
        // admin's status selector shows. A new return has no status to keep, so an empty one would pass as kept.
        private async Task<IList<string>> ValidateStatusChangeAsync(Return storedReturn, Return orderReturn)
        {
            if (storedReturn == null && string.IsNullOrEmpty(orderReturn.Status))
            {
                return ["A return needs a status."];
            }

            if (ReturnStatus.Normalize(storedReturn?.Status).EqualsIgnoreCase(ReturnStatus.Normalize(orderReturn.Status)) ||
                (await GetEditableStatusesAsync(storedReturn)).Contains(orderReturn.Status, StringComparer.OrdinalIgnoreCase))
            {
                return [];
            }

            return [$"Status '{storedReturn?.Status}' cannot be changed to '{orderReturn.Status}' by an edit."];
        }

        private async Task<IList<string>> GetEditableStatusesAsync(Return storedReturn)
        {
            var setting = await _settingsManager.GetObjectSettingAsync(ModuleConstants.Settings.General.OrderStatus.Name);

            return (setting?.AllowedValues ?? [])
                .OfType<string>()
                .Where(x => _stateProvider.CanSetStatus(storedReturn, x))
                .ToList();
        }

        // The dictionary keeps both spellings of cancelled so that returns stored with either keep their
        // label, but only one is offered: the one the return has, else the one the flow writes.
        private static IEnumerable<string> OfferOneSpelling(IEnumerable<string> statuses, string currentStatus)
        {
            return statuses
                .GroupBy(ReturnStatus.Normalize, StringComparer.OrdinalIgnoreCase)
                .Select(spellings =>
                    spellings.FirstOrDefault(x => x.EqualsIgnoreCase(currentStatus)) ??
                    spellings.FirstOrDefault(x => x.EqualsIgnoreCase(spellings.Key)) ??
                    spellings.First());
        }

        // A decided return is the set of lines the decision was made on: a line added afterwards would
        // hold stock nobody approved, a line dropped would take its decision with it, and a decided line
        // keeps the quantity the decision was measured against.
        private IEnumerable<string> ValidateLineChanges(Return storedReturn, Return orderReturn)
        {
            if (storedReturn == null || !storedReturn.LineItems.Any(_stateProvider.IsDecided))
            {
                yield break;
            }

            var storedIds = storedReturn.LineItems.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var newIds = orderReturn.LineItems.Select(x => x.Id ?? string.Empty).ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (!storedIds.SetEquals(newIds))
            {
                yield return $"Return '{storedReturn.Number}' has been approved or declined, so its lines cannot be added or removed.";
            }

            var changedLineItem = storedReturn.LineItems
                .Where(_stateProvider.IsDecided)
                .FirstOrDefault(stored => orderReturn.LineItems.Any(x => x.Id.EqualsIgnoreCase(stored.Id) && x.Quantity != stored.Quantity));

            if (changedLineItem != null)
            {
                yield return $"Line '{changedLineItem.Id}' has been approved or declined, so its quantity cannot be changed.";
            }
        }

        // Authorizing records the decision and the save stamps the submit; an edit keeps both as stored.
        private static void KeepDecisions(Return orderReturn, Return storedReturn)
        {
            orderReturn.RejectReason = storedReturn?.RejectReason;
            orderReturn.SubmittedDate = storedReturn?.SubmittedDate;

            foreach (var lineItem in orderReturn.LineItems)
            {
                var storedLineItem = storedReturn?.LineItems.FirstOrDefault(x => x.Id.EqualsIgnoreCase(lineItem.Id));

                lineItem.ApprovedQuantity = storedLineItem?.ApprovedQuantity ?? 0;
                lineItem.RejectReason = storedLineItem?.RejectReason;
                lineItem.ItemState = storedLineItem?.ItemState;
            }
        }

        // A return shows what an order shows: the order only to those who may read orders, through the
        // Orders module's data protection, and a line's price only to those who may read that order's prices.
        protected virtual async Task ReduceDetailsForCurrentUser(IList<Return> returns, bool withOrders)
        {
            if (returns.IsNullOrEmpty())
            {
                return;
            }

            var orderIds = returns.Select(x => x.OrderId).Where(x => !string.IsNullOrEmpty(x)).Distinct().ToList();
            var ordersById = orderIds.Count == 0
                ? new Dictionary<string, CustomerOrder>(StringComparer.OrdinalIgnoreCase)
                : (await _orderDataProtectionService.GetAsync(orderIds)).ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
            var canReadOrders = withOrders && CanReadOrders();

            foreach (var orderReturn in returns)
            {
                var order = ordersById.GetValueOrDefault(orderReturn.OrderId ?? string.Empty);

                if (!await CanReadPrices(orderReturn, order))
                {
                    foreach (var lineItem in orderReturn.LineItems ?? [])
                    {
                        lineItem.Price = 0;
                    }
                }

                orderReturn.Order = canReadOrders ? order : null;
            }
        }

        protected virtual bool CanReadOrders()
        {
            return User.HasGlobalPermission(OrderPermissions.Read);
        }

        // A return whose order is gone is judged as an order of its store would be.
        protected virtual Task<bool> CanReadPrices(Return orderReturn, CustomerOrder order)
        {
            if (order == null)
            {
                order = AbstractTypeFactory<CustomerOrder>.TryCreateInstance();
                order.Id = orderReturn.OrderId;
                order.StoreId = orderReturn.StoreId;
            }

            return _orderDataProtectionService.CanReadPricesAsync(order);
        }

        // What a return was raised for is fixed once it exists: its order, its number, and for each line the
        // order line and product it returns. An edit changes what is asked, not what it is asked about.
        // A new return is numbered by the save and takes its order number from the order.
        private static void KeepStoredSnapshots(Return orderReturn, Return storedReturn)
        {
            orderReturn.Number = storedReturn?.Number;
            orderReturn.OrderNumber = storedReturn?.OrderNumber;

            if (storedReturn == null)
            {
                return;
            }

            orderReturn.OrderId = storedReturn.OrderId;

            foreach (var lineItem in orderReturn.LineItems)
            {
                var storedLineItem = storedReturn.LineItems.FirstOrDefault(x => x.Id.EqualsIgnoreCase(lineItem.Id));

                if (storedLineItem == null)
                {
                    continue;
                }

                lineItem.OrderLineItemId = storedLineItem.OrderLineItemId;
                lineItem.ProductId = storedLineItem.ProductId;
                lineItem.Sku = storedLineItem.Sku;
                lineItem.OrderedQuantity = storedLineItem.OrderedQuantity;
            }
        }

        // A decided line keeps the price it was decided at. A caller who cannot read the order's prices was
        // sent none, so what they post is not a price: a stored line keeps its own, and a new one is left
        // for the save to take from the order.
        private async Task KeepPricesForCurrentUser(Return orderReturn, Return storedReturn, CustomerOrder order)
        {
            var canReadPrices = await CanReadPrices(orderReturn, order);

            foreach (var lineItem in orderReturn.LineItems)
            {
                var storedLineItem = storedReturn?.LineItems.FirstOrDefault(x => x.Id.EqualsIgnoreCase(lineItem.Id));

                if (storedLineItem == null)
                {
                    lineItem.Price = canReadPrices ? lineItem.Price : 0;
                }
                else if (!canReadPrices || _stateProvider.IsDecided(storedLineItem))
                {
                    lineItem.Price = storedLineItem.Price;
                }
            }
        }
    }
}

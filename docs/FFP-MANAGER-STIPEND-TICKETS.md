# FFP Manager stipend tickets

Implementation specification for Finance, FFP Manager and Aegis.Cafeteria Services
Draft for review · 18 December 2026

## Scope and decisions

**Confirmed workflow** — Finance applies stipend tickets from FFP Manager. Cafeteria Services on Kratos owns the financial record. The POS receives the result and shows it to the employee. There is no cashier issuance action. Accounts track money only. Do not maintain assigned, remaining or unclaimed ticket counts.

**Proposed first release** — One employee per submission, a whole-number multiplier for this deduction only, current open cafeteria month only. Finance records a cafeteria deduction. This action does not disburse cash, create a purchase, change monthly funding rates or issue a payroll payment.

The proposed quantity is a calculation input only. The ledger, receipts and reports contain monetary amounts without a ticket counter. See [acceptance scope](PERMANENT-ACCEPTANCE.md#legacy-workflow-scope).

Finance must settle the following policy choices before production posting. The examples and acceptance criteria use the recommended column.

| Decision | Recommended rule | Why it matters |
|---|---|---|
| Value of one ticket | Use the unique positive FFP04.Price from LunchItems at confirmation. Store the rate with the posting. | This follows the legacy ticket action. Neither the FFP02 credit rate nor the FFP00 subsidy rate establishes the stipend value. |
| Funding limit | Require both available spending credit and remaining company subsidy to cover the entire deduction. Reject excess without partial posting. | Current payroll calculations subtract stipends from subsidy before covering purchases. An excess can shift earlier purchases onto payroll. |
| Corrections | Restrict reversals to authorized Finance supervisors. Reverse the original amount once, with reason, in the same open period. | A reversal needs a separate audited financial operation. Confirm its FFP scan mapping and reporting treatment before enabling it. |

Bulk issuance, backdating, closed-month adjustments and cash disbursement are outside this release. Until a reversal workflow is approved, route errors to Finance for controlled correction with the original receipt. Never delete a posting or use additional credit as a reversal.

## Finance workflow

1. Open an employee in FFP Manager and select **Stipend Tickets**. Reuse the existing employee action. The action requires a dedicated Finance permission distinct from generic employee posting and additional credit.
2. Load a fresh quote from Cafeteria Services. Show employee name and employee number, cafeteria month, available funds, remaining company subsidy, and the read-only ticket value. Show a specific explanation if the employee cannot receive tickets.
3. Enter **Number of tickets** (whole number, minimum 1) and **Reason** (required, trimmed, maximum 500 characters). Display the total deduction and before/after funds and subsidy. No editable rate, amount or operator identity.
4. Select **Review**. Show a confirmation such as “Apply 2 stipend tickets at $500.00 each to this employee for December 2026? Available funds will decrease by $1,000.00.” Include the employee identity and resulting balances. **Cancel** makes no change.
5. Select **Confirm** once. Disable duplicate submission while waiting. On success show the service receipt, rate, amount, resulting balances, operator and posting time. Refresh the employee from Services. Show downstream publication separately from acceptance.
6. Finance can retrieve a receipt or resume an uncertain submission after restarting FFP Manager. Employee-facing history shows the date, deduction and resulting account information. Keep internal reasons and operator identifiers off the public display.

## Ownership and current implementation

| Area | Existing implementation | Required change |
|---|---|---|
| FFP Manager | `Common/FFP.Module/Controllers/Data/ToBeReWritten/EmployeeViewController.cs` and its designer implement **Stipend Deduction** with amount entry, Windows credentials and an in-memory retry ID. | Replace amount entry with the workflow above. Keep pending requests durable. Verify the controller is registered in the deployed build. |
| Legacy FFP Manager | `Common/FFP.Module/DataOperations/HumanResources.cs` contains `UseStipendTicket`, which changes balances, decrements a ticket and writes a scan directly. | Retire this write path for the migrated action. Never call both paths. Leave legacy ticket counters untouched. |
| Services | `FinancialManagementEndpoints.ProcessStipendAsync` accepts CustomerId, Amount, Reason and OperationId at `POST /api/management/stipends`. It checks eligibility, serializes requests per employee and records a stipend event. | Add the ticket contract below. Enforce Finance authorization, current-period checks, rates, quantity and sufficient funds on the server. Existing amount entry alone cannot implement these guarantees. |
| Integration | `FfpManagerIntegrationProvider` publishes a stipend reduction as scan type 4 (004). | Read FFP04 as a reserved policy item. Publish one positive deduction scan per accepted operation, keyed by TransmissionID. Publish the monetary deduction only. Keep FFP04 out of sale imports. |
| POS and reporting | Existing stipend events flow through management synchronization, account calculations, statements, payroll and close. | Keep the existing monetary event type and amount semantics. Preserve historical amount-only events. |

## Proposed service contract

These are new routes. Implement and deploy Services support before enabling the new Finance action. Use the configured HTTPS service address and a verified operator identity. Confirm that the FFP Manager authentication mechanism works with Kratos. Enforce the dedicated stipend policy server-side, including any remaining amount-based entry point. Generic management access alone must not grant issuance.

| Method and route | Request | Result |
|---|---|---|
| `POST /api/management/stipend-tickets/quote` | CustomerId, Quantity | Employee and period, FFP04 rate, funds and subsidy before/after, deduction, expiry and opaque quote ID. No financial write. |
| `POST /api/management/stipend-tickets` | OperationId (UUID), CustomerId, Quantity, Reason, QuoteId | 201 with immutable receipt for a new posting. 200 with the same receipt for an identical retry. |
| `GET /api/management/stipend-tickets/{operationId}` | Authorized operation ID | Receipt and publication status, or 404 if no committed operation is found. Restrict lookup to authorized Finance users. |

The receipt includes OperationId, event sequence, CustomerId, year/month, unit price, amount, before/after monetary balances, authenticated actor and service timestamp. Keep the current publication status separate from the immutable receipt.

### Posting and failure handling

- Validate active and eligible employee, authoritative open month, no close in progress, unique valid FFP04 price and positive whole quantity. Use decimal arithmetic and the accounting currency precision. Reject invalid or ambiguous rates. Never substitute another code or default price.
- Recheck the quote against the employee, quantity, actor, period, policy and latest ledger state at commit. Serialize competing deductions and coordinate with month close. A changed quote requires fresh review. Reject when account data is incomplete or cannot be trusted. Define how unsynchronized POS sales are reconciled before live rollout.
- Persist a generated OperationId and exact request before sending. After authorization, check for an existing operation **before** quote expiry or balance validation. Compare employee, action, operator and original request. A reused ID with different data returns 409. Enforce uniqueness in persistent storage across concurrent requests.
- Commit the financial event, receipt and audit linkage atomically. Record the original rate, period, reason, authenticated operator and before/after figures. Retain the existing durable event publication mechanism. Do not post a second independent debit to FFP Manager or the POS.
- On timeout, lost response or an ambiguous server failure show “Posting status unknown. Check this receipt before trying again.” Query by ID, then retry with the same ID and payload if needed. A 404 immediately after timeout does not prove the first request failed. Block a new submission for that unresolved operation.
- For 401 prompt sign-in. For 403 explain the missing Finance permission. For 400 show the invalid field. For 409 explain the business conflict and how to refresh or correct it. Log technical details server-side with the operation ID. Never display raw responses, stack traces or credentials.
- Distinguish **Posted — publication pending** from **Rejected**. Retry publication using the same TransmissionID. A delayed FFP scan or POS refresh must never prompt Finance to issue the tickets again.

## Accounting example

With 22 eligible days at $900 credit and $650 subsidy, the monthly limits are $19,800 and $14,300. After $1,500 of cafeteria purchases, assume two tickets at an **illustrative** FFP04 price of $500 each. The live FFP04 price has not been verified.

| Measure | Before | After |
|---|---:|---:|
| Monthly credit limit | $19,800 | $19,800 |
| Available funds | $18,300 | $17,300 |
| Company subsidy remaining | $12,800 | $11,800 |
| Employee-funded remaining | $5,500 | $5,500 |
| Purchase expenditure | $1,500 | $1,500 |
| Stipend deductions | $0 | $1,000 |
| Payroll deduction | $0 | $0 |

For this policy the monetary ceiling is the lesser of available funds and remaining subsidy. Validate the quoted deduction against this monetary ceiling. Stipends are separate from purchase expenditure. Do not subtract a stipend twice when projecting balances or preparing payroll.

## Acceptance and rollout

Test on an isolated database and a test FFP integration. No live tickets are needed for acceptance.

1. Verify Finance can post and a cashier or unauthorized manager cannot post, including direct API requests. The audit identifies the actual operator.
2. Reproduce the example above. Verify one receipt, one stipend event, one type-004 scan, no change to legacy counters and identical resulting balances in FFP Manager, the POS and customer display. Confirm a later FFP04 price change does not revalue the receipt.
3. Verify exact-limit success and rejection of insufficient subsidy with ample credit, insufficient funds, zero/fractional quantities, blank reasons, missing/duplicate/invalid rates, ineligible staff and closed or unopened months. Rejections produce no deduction.
4. Exercise concurrent operators, a changed quote, month close during review, a double-click, a timeout after commit and a restart before retry. Confirm no duplicate deduction or negative balance and reject conflicting reuse of an ID.
5. Disconnect FFP publication and POS synchronization independently. Restore each, verify one scan and one POS deduction, then replay the event. Confirm no duplicates and that prior amount-only stipends remain readable.
6. Reconcile ledger, payroll, monthly close and employee history. Verify the stipend is excluded from purchase totals and the employee-funded amount is preserved under the proposed limit.
7. Before rollout, obtain Finance sign-off on the three decisions above, verify FFP04 and permission mapping, and identify any pending legacy submissions. Enable the new action only after the service contract is available. If rollout is paused, disable issuance and retain committed events and pending receipt IDs for reconciliation.

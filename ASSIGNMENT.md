# Team Expense API

## Tech Stack

* .NET 10 or later
* Entity Framework Core
* PostgreSQL or SQLite
* Docker is optional

> You're welcome to use AI tools, but please make sure you can explain every part of your code. We'll go through it together in a follow-up call.

## What to Build: A Team Expense API

1. **Multi-tenancy:** Two companies, one app. Each request belongs to one company, taken from the logged-in user or a request header. A company must never see another company's data.
2. **Submit expenses:** Submit expenses with an amount, date, description, and category.
3. **List expenses:** List expenses with filters (date range, status) and paging. It should stay fast with 100,000 records.
4. **Approve or reject expenses:**
   * Only users with the "Approver" permission can approve or reject.
   * Nobody can approve their own expense.
   * An expense that's already approved can't be approved again.
   * When a rule is broken, return a clear error message, not a server error.
5. **Payment webhook:** `POST /webhooks/payment` with an `eventId`. The same event may arrive more than once, but it must be processed only once.
6. **Notification after approval:** A background process "sends" a notification (writing it to the log is enough). If the app crashes right after an approval, the notification must still go out once the app restarts.
7. **Monthly total per company:** Cache this value and make sure it updates when an expense changes.
8. **Duplicate check:** Warn when a new expense looks like a duplicate (same user, same amount, within 3 days, similar description). Please explain your logic in the README.
9. **Tests:** At least 5 meaningful tests, covering the rules in points 4, 5, and 8.

## Bonus (Optional)

* Suggest a category from the expense description using any AI model. A fake or mock model is fine. Please handle the cases where the model returns an invalid answer or doesn't respond.

## README Should Include

* How to run the project
* The key decisions you made and why
* What you would improve with more time
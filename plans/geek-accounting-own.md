# Geek Accounting and CRM, built as our own

Status: draft written by Claude on 2026-12-06 for Jeff to review. Nothing here is accepted. No code is written.

## Goal

Accounting and customer records that belong to Geek @ Your Spot outright. No AccountGo code is copied into it: AccountGo is AGPL, and code taken from it would make this AGPL too. AccountGo can be read to learn how accounting screens behave; its code is not pasted.

## Where it lives

Inside the existing platform, not as a new application:

- Sign-in is GeekOAuth. There is no second login.
- Routes are on GeekAPI (`/api/books/...`). Storage is GeekRepository, schema `geek_books`, in the same database. Nothing else reaches the tables.
- One book per business. A restaurant on OrderStack Catering has its own book.

## First slice: what catering needs to bill a customer

1. **Customers and contacts.** A company, its contacts, billing email, payment terms, credit limit, tax-exempt certificate and expiry. Open question below on whether this is `geek_crm` or new tables.
2. **Invoices.** Lines with quantity, unit price and tax. Draft, then issued, then paid or void. An issued invoice is never edited: a change is a credit note plus a new invoice.
3. **Payments.** A deposit or a payment applied to one or more invoices. A refund is a credit note, never a deleted payment.
4. **What each customer owes.** Balance and aging (current, 30, 60, 90 days).
5. **The ledger underneath.** Every issued invoice, payment and credit note posts a balanced journal entry. The chart of accounts starts with the accounts those entries need: receivables, sales, sales tax payable, cash, card processor clearing, processor fees. A posted entry is reversed, never changed. Amounts are whole cents.

Catering then calls `/api/books` instead of AccountGo. Catering still keeps only the job and the ids of the customer and invoice, so its screens barely change.

## Later

- Reports: profit and loss, balance sheet, sales tax owed.
- Export to QuickBooks and Xero for restaurants whose accountant uses them.
- Bills and expenses, bank feeds and reconciliation. Not in the first slice.
- Payroll is out.

## AccountGo meanwhile

The AccountGo copy keeps running until this covers catering's invoices. Then catering is switched over and AccountGo's Railway service and Vercel site are removed. Today's catering-to-AccountGo link (draft invoices) is the stopgap until then.

## Open questions for Jeff

1. Customers: build on `geek_crm` (its participant and organization tables already exist) or new tables in `geek_books`? `geek_crm` avoids two customer lists; new tables avoid inheriting what is lame about it.
2. Screens: one Geek Accounting web app that every product links to, or accounting pages inside each product?
3. First slice as listed, or smaller (customers and invoices only, ledger after)?

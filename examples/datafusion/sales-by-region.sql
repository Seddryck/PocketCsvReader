SELECT region, COUNT(*) AS orders, CAST(SUM(amount) AS DECIMAL(12, 2)) AS total_amount
FROM sales
WHERE region = 'west' AND customer_id <> 2
GROUP BY region;

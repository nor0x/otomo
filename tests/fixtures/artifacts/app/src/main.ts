const button = document.querySelector<HTMLButtonElement>('#count')!;
let count = 0;
button.addEventListener('click', () => {
	count += 1;
	button.textContent = String(count);
});
